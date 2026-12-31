using Attendance.Data.Entities;
using Attendance.Web.Models;
using Attendance.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Attendance.Web.Controllers;

/// <summary>
/// Both HR and Admin can read reports; Admin is additive rather than a superset
/// role, so it is listed explicitly.
/// </summary>
[Authorize(Roles = $"{RoleNames.HR},{RoleNames.Admin}")]
public class ReportsController(
    ReportService reports,
    ExcelExporter excel,
    PdfExporter pdf,
    ILogger<ReportsController> logger) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] ReportQuery query, CancellationToken ct)
    {
        var result = await reports.GetAsync(query, ct);
        return View(result);
    }

    [HttpGet]
    public async Task<IActionResult> ExportExcel([FromQuery] ReportQuery query, CancellationToken ct)
    {
        var result = await reports.GetAsync(query, ct, forExport: true);

        logger.LogInformation("User {User} exported {Rows} rows to Excel ({Period} {From}..{To}).",
            User.Identity?.Name, result.Rows.Count, query.Period, result.RangeFrom, result.RangeTo);

        return File(excel.Build(result), ExcelExporter.ContentType, ExcelExporter.FileName(result));
    }

    [HttpGet]
    public async Task<IActionResult> ExportPdf([FromQuery] ReportQuery query, CancellationToken ct)
    {
        var result = await reports.GetAsync(query, ct, forExport: true);

        logger.LogInformation("User {User} exported {Rows} rows to PDF ({Period} {From}..{To}).",
            User.Identity?.Name, result.Rows.Count, query.Period, result.RangeFrom, result.RangeTo);

        return File(pdf.Build(result), PdfExporter.ContentType, PdfExporter.FileName(result));
    }
}
