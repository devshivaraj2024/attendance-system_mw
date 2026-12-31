using Attendance.Web.Models;
using ClosedXML.Excel;

namespace Attendance.Web.Services;

public class ExcelExporter(ReportService reports)
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public byte[] Build(ReportResult result)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add($"{result.Query.Period} Attendance");

        var isDaily = result.Query.Period == ReportPeriod.Daily;

        sheet.Cell(1, 1).Value = $"{result.Query.Period} Attendance Report";
        sheet.Cell(1, 1).Style.Font.Bold = true;
        sheet.Cell(1, 1).Style.Font.FontSize = 14;

        sheet.Cell(2, 1).Value =
            $"Range: {result.RangeFrom:yyyy-MM-dd} to {result.RangeTo:yyyy-MM-dd}   |   " +
            $"Time zone: {result.TimeZoneDisplay}   |   Generated: {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC";
        sheet.Cell(2, 1).Style.Font.FontColor = XLColor.Gray;

        var filters = new List<string>();
        if (!string.IsNullOrWhiteSpace(result.Query.Employee)) filters.Add($"Employee: {result.Query.Employee}");
        if (!string.IsNullOrWhiteSpace(result.Query.Department)) filters.Add($"Department: {result.Query.Department}");
        sheet.Cell(3, 1).Value = filters.Count > 0 ? string.Join("   |   ", filters) : "Filters: none";
        sheet.Cell(3, 1).Style.Font.FontColor = XLColor.Gray;

        var headerRow = 5;
        var headers = isDaily
            ? new[] { "No.", "Employee ID", "Username", "Name", "Department", "Date", "First Logon", "Last Logoff", "Active Hours", "Active Minutes", "Machines", "Status" }
            : new[] { "No.", "Employee ID", "Username", "Name", "Department", "Period", "Days Present", "Days Partial", "Active Hours", "Active Minutes" };

        for (var i = 0; i < headers.Length; i++)
        {
            var cell = sheet.Cell(headerRow, i + 1);
            cell.Value = headers[i];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1f3864");
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        }

        var row = headerRow + 1;
        foreach (var r in result.Rows)
        {
            var col = 1;
            sheet.Cell(row, col++).Value = r.SerialNo;
            sheet.Cell(row, col++).Value = r.EmployeeId ?? string.Empty;
            sheet.Cell(row, col++).Value = r.Username;
            sheet.Cell(row, col++).Value = r.DisplayName ?? string.Empty;
            sheet.Cell(row, col++).Value = r.Department ?? string.Empty;
            sheet.Cell(row, col++).Value = r.PeriodLabel;

            if (isDaily)
            {
                // Written as text in the reporting zone: an Excel serial date
                // would silently re-render in the reader's locale and lose the
                // zone the report was actually computed in.
                sheet.Cell(row, col++).Value = FormatTime(reports.ToLocal(r.FirstLogon));
                sheet.Cell(row, col++).Value = FormatTime(reports.ToLocal(r.LastLogoff));
                sheet.Cell(row, col++).Value = r.ActiveHoursDisplay;
                sheet.Cell(row, col++).Value = r.TotalActiveMinutes;
                sheet.Cell(row, col++).Value = r.MachineCount ?? 0;

                var statusCell = sheet.Cell(row, col++);
                statusCell.Value = r.Status ?? string.Empty;
                statusCell.Style.Font.FontColor = r.Status switch
                {
                    "Present" => XLColor.FromHtml("#1e7b34"),
                    "Partial" => XLColor.FromHtml("#a1660a"),
                    _ => XLColor.FromHtml("#b02a2a")
                };
            }
            else
            {
                sheet.Cell(row, col++).Value = r.DaysPresent ?? 0;
                sheet.Cell(row, col++).Value = r.DaysPartial ?? 0;
                sheet.Cell(row, col++).Value = r.ActiveHoursDisplay;
                sheet.Cell(row, col++).Value = r.TotalActiveMinutes;
            }

            row++;
        }

        if (result.Rows.Count > 0)
        {
            var totalRow = row;
            sheet.Cell(totalRow, 1).Value = "TOTAL";
            sheet.Cell(totalRow, 1).Style.Font.Bold = true;

            // "Active Minutes" column shifted right by the two new leading columns (No., Employee ID).
            var minutesCol = 10;
            sheet.Cell(totalRow, minutesCol).Value = result.Rows.Sum(r => r.TotalActiveMinutes);
            sheet.Cell(totalRow, minutesCol).Style.Font.Bold = true;

            sheet.Cell(totalRow, minutesCol - 1).Value =
                $"{result.Rows.Sum(r => r.TotalActiveMinutes) / 60}h {result.Rows.Sum(r => r.TotalActiveMinutes) % 60:00}m";
            sheet.Cell(totalRow, minutesCol - 1).Style.Font.Bold = true;

            sheet.Range(headerRow, 1, totalRow - 1, headers.Length).SetAutoFilter();
        }

        sheet.SheetView.FreezeRows(headerRow);
        sheet.Columns().AdjustToContents();

        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        return ms.ToArray();
    }

    private static string FormatTime(DateTime? local) => local?.ToString("yyyy-MM-dd HH:mm") ?? "—";

    public static string FileName(ReportResult result) =>
        $"attendance-{result.Query.Period.ToString().ToLowerInvariant()}-{result.RangeFrom:yyyyMMdd}-{result.RangeTo:yyyyMMdd}.xlsx";
}
