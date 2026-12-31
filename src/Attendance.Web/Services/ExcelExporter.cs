using Attendance.Web.Models;
using ClosedXML.Excel;

namespace Attendance.Web.Services;

public class ExcelExporter(ReportService reports)
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public byte[] Build(ReportResult result)
    {
        if (result.Query.Period == ReportPeriod.Cycle)
            return BuildCycle(result);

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

    private static byte[] BuildCycle(ReportResult result)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Monthly Attendance");

        var headers = new[]
        {
            "Employee ID", "Employee Name", "Department", "From Date", "To Date",
            "Total Days", "Holiday Days", "Working Days", "Present Days", "Partial Days",
            "Absent Days*", "Total Active Hours", "Holiday Active Hours", "Working Day Active Hours"
        };

        var titleRange = sheet.Range(1, 1, 1, headers.Length);
        titleRange.Merge();
        titleRange.Value = "MONTHLY ATTENDANCE REPORT";
        titleRange.Style.Font.Bold = true;
        titleRange.Style.Font.FontSize = 14;
        titleRange.Style.Font.FontColor = XLColor.White;
        titleRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#1f3864");
        titleRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        titleRange.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        sheet.Row(1).Height = 26;

        var filters = new List<string>();
        if (!string.IsNullOrWhiteSpace(result.Query.Employee)) filters.Add($"Employee: {result.Query.Employee}");
        if (!string.IsNullOrWhiteSpace(result.Query.Department)) filters.Add($"Department: {result.Query.Department}");
        var filterNote = filters.Count > 0 ? $" | {string.Join(" | ", filters)}" : "";

        sheet.Cell(2, 1).Value =
            $"Reporting period: {result.RangeFrom:dd-MMM-yyyy} to {result.RangeTo:dd-MMM-yyyy} | Employees found in source data{filterNote}";
        sheet.Cell(2, 1).Style.Font.Italic = true;
        sheet.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#4b5563");

        sheet.Cell(3, 1).Value =
            $"Calendar: {result.CycleTotalDays} days; {result.CycleHolidayDays} holidays (Company Holidays + Sundays + 2nd & 4th Saturdays); {result.CycleWorkingDays} working days. " +
            "Active hours are split by calendar day; total active hours = holiday + working-day active hours. " +
            "Absent = working days - present days - partial days.";
        sheet.Cell(3, 1).Style.Font.Italic = true;
        sheet.Cell(3, 1).Style.Font.FontColor = XLColor.FromHtml("#c55a11");

        const int headerRow = 5;
        sheet.Row(headerRow).Height = 28;
        for (var i = 0; i < headers.Length; i++)
        {
            var cell = sheet.Cell(headerRow, i + 1);
            cell.Value = headers[i];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#3b69b5");
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            cell.Style.Alignment.WrapText = true;
        }

        var fromText = result.RangeFrom.ToString("dd-MMM-yyyy");
        var toText = result.RangeTo.ToString("dd-MMM-yyyy");

        var row = headerRow + 1;
        var zebra = false;
        foreach (var r in result.Rows)
        {
            var bg = zebra ? XLColor.FromHtml("#eef4fb") : XLColor.White;
            zebra = !zebra;

            var col = 1;
            sheet.Cell(row, col++).Value = string.IsNullOrWhiteSpace(r.EmployeeId) ? "Not provided" : r.EmployeeId;
            sheet.Cell(row, col++).Value = string.IsNullOrWhiteSpace(r.DisplayName) ? r.Username : r.DisplayName;
            sheet.Cell(row, col++).Value = r.Department ?? string.Empty;
            sheet.Cell(row, col++).Value = fromText;
            sheet.Cell(row, col++).Value = toText;
            sheet.Cell(row, col++).Value = result.CycleTotalDays;
            sheet.Cell(row, col++).Value = result.CycleHolidayDays;
            sheet.Cell(row, col++).Value = result.CycleWorkingDays;
            sheet.Cell(row, col++).Value = r.DaysPresent ?? 0;
            sheet.Cell(row, col++).Value = r.DaysPartial ?? 0;
            sheet.Cell(row, col++).Value = r.DaysAbsent ?? 0;

            var totalHrsCell = sheet.Cell(row, col++);
            totalHrsCell.Value = ReportRow.ToDecimalHours(r.TotalActiveMinutes);
            totalHrsCell.Style.NumberFormat.Format = "0.00";

            var holHrsCell = sheet.Cell(row, col++);
            holHrsCell.Value = ReportRow.ToDecimalHours(r.HolidayActiveMinutes ?? 0);
            holHrsCell.Style.NumberFormat.Format = "0.00";

            var workHrsCell = sheet.Cell(row, col++);
            workHrsCell.Value = ReportRow.ToDecimalHours(r.WorkingDayActiveMinutes ?? 0);
            workHrsCell.Style.NumberFormat.Format = "0.00";

            var dataRange = sheet.Range(row, 1, row, headers.Length);
            dataRange.Style.Fill.BackgroundColor = bg;
            sheet.Range(row, 4, row, headers.Length).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

            row++;
        }

        if (result.Rows.Count > 0)
            sheet.Range(headerRow, 1, row - 1, headers.Length).SetAutoFilter();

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
