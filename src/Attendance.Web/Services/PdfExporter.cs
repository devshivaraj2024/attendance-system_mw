using Attendance.Web.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Attendance.Web.Services;

public class PdfExporter(ReportService reports)
{
    public const string ContentType = "application/pdf";

    private static readonly string Navy = "#1f3864";
    private static readonly string Muted = "#6b7280";

    public byte[] Build(ReportResult result)
    {
        var isDaily = result.Query.Period == ReportPeriod.Daily;
        var isCycle = result.Query.Period == ReportPeriod.Cycle;

        var document = Document.Create(container =>
        {
            container.Page(page =>
            {
                // Landscape: the daily view has ten columns and wraps unreadably on portrait.
                page.Size(PageSizes.A4.Landscape());
                page.Margin(1.2f, Unit.Centimetre);
                page.DefaultTextStyle(t => t.FontSize(8).FontFamily(Fonts.Calibri));

                page.Header().Element(c => ComposeHeader(c, result));
                page.Content().PaddingVertical(8).Element(c => ComposeTable(c, result, isDaily, isCycle));

                page.Footer().AlignCenter().Text(text =>
                {
                    text.DefaultTextStyle(t => t.FontSize(7).FontColor(Muted));
                    text.Span("Page ");
                    text.CurrentPageNumber();
                    text.Span(" of ");
                    text.TotalPages();
                });
            });
        });

        return document.GeneratePdf();
    }

    private static void ComposeHeader(IContainer container, ReportResult result)
    {
        container.Column(col =>
        {
            col.Item().Text($"{result.Query.Period} Attendance Report")
                .FontSize(15).Bold().FontColor(Navy);

            col.Item().PaddingTop(2).Text(
                $"Range {result.RangeFrom:yyyy-MM-dd} to {result.RangeTo:yyyy-MM-dd}   ·   " +
                $"Time zone {result.TimeZoneDisplay}   ·   Generated {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC")
                .FontSize(8).FontColor(Muted);

            var filters = new List<string>();
            if (!string.IsNullOrWhiteSpace(result.Query.Employee)) filters.Add($"Employee: {result.Query.Employee}");
            if (!string.IsNullOrWhiteSpace(result.Query.Department)) filters.Add($"Department: {result.Query.Department}");

            col.Item().Text(filters.Count > 0 ? string.Join("   ·   ", filters) : "Filters: none")
                .FontSize(8).FontColor(Muted);

            if (result.Query.Period == ReportPeriod.Cycle)
            {
                col.Item().PaddingTop(2).Text(
                    $"Calendar: {result.CycleTotalDays} days; {result.CycleHolidayDays} holidays (Company Holidays + Sundays + 2nd & 4th Saturdays); {result.CycleWorkingDays} working days. " +
                    "Absent = working days - present days - partial days.")
                    .FontSize(7.5f).Italic().FontColor("#c55a11");
            }

            col.Item().PaddingTop(6).LineHorizontal(1).LineColor(Navy);
        });
    }

    private void ComposeTable(IContainer container, ReportResult result, bool isDaily, bool isCycle)
    {
        if (result.Rows.Count == 0)
        {
            container.PaddingTop(40).AlignCenter()
                .Text("No attendance data matched this filter.").FontSize(11).FontColor(Muted);
            return;
        }

        container.Table(table =>
        {
            table.ColumnsDefinition(columns =>
            {
                if (isCycle)
                {
                    columns.RelativeColumn(1.1f);   // emp id
                    columns.RelativeColumn(1.8f);   // name
                    columns.RelativeColumn(1.3f);   // department
                    columns.RelativeColumn(1.1f);   // from
                    columns.RelativeColumn(1.1f);   // to
                    columns.RelativeColumn(0.7f);   // total
                    columns.RelativeColumn(0.7f);   // hol
                    columns.RelativeColumn(0.7f);   // work
                    columns.RelativeColumn(0.7f);   // present
                    columns.RelativeColumn(0.7f);   // partial
                    columns.RelativeColumn(0.7f);   // absent
                    columns.RelativeColumn(1.0f);   // total hrs
                    columns.RelativeColumn(1.0f);   // hol hrs
                    columns.RelativeColumn(1.0f);   // work hrs
                    return;
                }

                columns.RelativeColumn(0.5f);   // no.
                columns.RelativeColumn(1.1f);   // employee id
                columns.RelativeColumn(1.4f);   // username
                columns.RelativeColumn(1.8f);   // name
                columns.RelativeColumn(1.5f);   // department
                columns.RelativeColumn(1.3f);   // period

                if (isDaily)
                {
                    columns.RelativeColumn(1.5f);   // first logon
                    columns.RelativeColumn(1.5f);   // last logoff
                    columns.RelativeColumn(1.0f);   // active
                    columns.RelativeColumn(0.7f);   // machines
                    columns.RelativeColumn(0.9f);   // status
                }
                else
                {
                    columns.RelativeColumn(0.9f);   // days present
                    columns.RelativeColumn(0.9f);   // days partial
                    columns.RelativeColumn(1.0f);   // active
                }
            });

            // Repeats on every page break, so page 7 of an export is still readable.
            table.Header(header =>
            {
                var headers = isCycle
                    ? new[] { "Emp ID", "Employee Name", "Department", "From", "To", "Total", "Hol.", "Work", "Pres.", "Part.", "Abs.", "Total Hrs", "Hol. Hrs", "Work Hrs" }
                    : isDaily
                        ? new[] { "No.", "Emp ID", "Username", "Name", "Department", "Date", "First Logon", "Last Logoff", "Active", "Mach.", "Status" }
                        : new[] { "No.", "Emp ID", "Username", "Name", "Department", "Period", "Present", "Partial", "Active" };

                foreach (var h in headers)
                    header.Cell().Element(HeaderCell).Text(h).Bold().FontColor(Colors.White);
            });

            var fromText = result.RangeFrom.ToString("dd-MMM-yyyy");
            var toText = result.RangeTo.ToString("dd-MMM-yyyy");

            var zebra = false;
            foreach (var r in result.Rows)
            {
                var bg = zebra ? "#f3f4f6" : "#ffffff";
                zebra = !zebra;

                IContainer Cell(IContainer c) => c.Background(bg).BorderBottom(0.5f).BorderColor("#e5e7eb").PaddingVertical(3).PaddingHorizontal(4);

                if (isCycle)
                {
                    table.Cell().Element(Cell).Text(string.IsNullOrWhiteSpace(r.EmployeeId) ? "Not provided" : r.EmployeeId);
                    table.Cell().Element(Cell).Text(string.IsNullOrWhiteSpace(r.DisplayName) ? r.Username : r.DisplayName);
                    table.Cell().Element(Cell).Text(r.Department ?? "—");
                    table.Cell().Element(Cell).Text(fromText);
                    table.Cell().Element(Cell).Text(toText);
                    table.Cell().Element(Cell).Text(result.CycleTotalDays.ToString());
                    table.Cell().Element(Cell).Text(result.CycleHolidayDays.ToString());
                    table.Cell().Element(Cell).Text(result.CycleWorkingDays.ToString());
                    table.Cell().Element(Cell).Text((r.DaysPresent ?? 0).ToString());
                    table.Cell().Element(Cell).Text((r.DaysPartial ?? 0).ToString());
                    table.Cell().Element(Cell).Text((r.DaysAbsent ?? 0).ToString());
                    table.Cell().Element(Cell).Text(ReportRow.ToDecimalHours(r.TotalActiveMinutes).ToString("0.00"));
                    table.Cell().Element(Cell).Text(ReportRow.ToDecimalHours(r.HolidayActiveMinutes ?? 0).ToString("0.00"));
                    table.Cell().Element(Cell).Text(ReportRow.ToDecimalHours(r.WorkingDayActiveMinutes ?? 0).ToString("0.00"));
                    continue;
                }

                table.Cell().Element(Cell).Text(r.SerialNo.ToString());
                table.Cell().Element(Cell).Text(r.EmployeeId ?? "—");
                table.Cell().Element(Cell).Text(r.Username);
                table.Cell().Element(Cell).Text(r.DisplayName ?? "—");
                table.Cell().Element(Cell).Text(r.Department ?? "—");
                table.Cell().Element(Cell).Text(r.PeriodLabel);

                if (isDaily)
                {
                    table.Cell().Element(Cell).Text(FormatTime(reports.ToLocal(r.FirstLogon)));
                    table.Cell().Element(Cell).Text(FormatTime(reports.ToLocal(r.LastLogoff)));
                    table.Cell().Element(Cell).Text(r.ActiveHoursDisplay);
                    table.Cell().Element(Cell).Text((r.MachineCount ?? 0).ToString());
                    table.Cell().Element(Cell).Text(r.Status ?? "—").FontColor(StatusColor(r.Status));
                }
                else
                {
                    table.Cell().Element(Cell).Text((r.DaysPresent ?? 0).ToString());
                    table.Cell().Element(Cell).Text((r.DaysPartial ?? 0).ToString());
                    table.Cell().Element(Cell).Text(r.ActiveHoursDisplay);
                }
            }

            if (isCycle)
            {
                var totalMin = result.Rows.Sum(r => r.TotalActiveMinutes);
                var holMin = result.Rows.Sum(r => r.HolidayActiveMinutes ?? 0);
                var workMin = result.Rows.Sum(r => r.WorkingDayActiveMinutes ?? 0);

                table.Cell().ColumnSpan(11).Element(TotalCell).AlignRight().Text("TOTAL").Bold();
                table.Cell().Element(TotalCell).Text(ReportRow.ToDecimalHours(totalMin).ToString("0.00")).Bold();
                table.Cell().Element(TotalCell).Text(ReportRow.ToDecimalHours(holMin).ToString("0.00")).Bold();
                table.Cell().Element(TotalCell).Text(ReportRow.ToDecimalHours(workMin).ToString("0.00")).Bold();
                return;
            }

            var totalMinutes = result.Rows.Sum(r => r.TotalActiveMinutes);
            // +2 for the new leading No. and Employee ID columns.
            var spanBefore = isDaily ? 8 : 8;

            table.Cell().ColumnSpan((uint)spanBefore).Element(TotalCell).AlignRight().Text("TOTAL").Bold();
            table.Cell().Element(TotalCell).Text($"{totalMinutes / 60}h {totalMinutes % 60:00}m").Bold();

            if (isDaily)
            {
                table.Cell().Element(TotalCell).Text("");
                table.Cell().Element(TotalCell).Text("");
            }
        });
    }

    private static string StatusColor(string? status) => status switch
    {
        "Present" => "#1e7b34",
        "Partial" => "#a1660a",
        _ => "#b02a2a"
    };

    private static IContainer HeaderCell(IContainer c) =>
        c.Background(Navy).PaddingVertical(4).PaddingHorizontal(4);

    private static IContainer TotalCell(IContainer c) =>
        c.Background("#e8eaf0").BorderTop(1).BorderColor(Navy).PaddingVertical(4).PaddingHorizontal(4);

    private static string FormatTime(DateTime? local) => local?.ToString("MM-dd HH:mm") ?? "—";

    public static string FileName(ReportResult result) =>
        $"attendance-{result.Query.Period.ToString().ToLowerInvariant()}-{result.RangeFrom:yyyyMMdd}-{result.RangeTo:yyyyMMdd}.pdf";
}
