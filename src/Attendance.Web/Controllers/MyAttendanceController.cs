using Attendance.Data;
using Attendance.Data.Entities;
using Attendance.Web.Models;
using Attendance.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Web.Controllers;

public class MyAttendanceViewModel
{
    public ReportResult Report { get; set; } = new();
    public string DisplayName { get; set; } = string.Empty;
    public string? EmployeeId { get; set; }
    public string? Department { get; set; }
    public bool HasHolidayList { get; set; }
    public IReadOnlyList<Holiday> UpcomingHolidays { get; set; } = [];
    public IReadOnlyList<OnDutyRequest> OnDutyRequests { get; set; } = [];
}

/// <summary>Holiday page: the manual list and the optional uploaded PDF.</summary>
public class EmployeeHolidaysViewModel
{
    public IReadOnlyList<Holiday> Holidays { get; set; } = [];
    public HolidayDocument? Document { get; set; }
    public DateOnly Today { get; set; }
}

/// <summary>
/// Employee self-service. Any authenticated user (the Employee baseline role)
/// can see ONLY their own attendance and the holiday list. The username is taken
/// from the signed-in identity, never from the request, so one employee can
/// never view another's data.
/// </summary>
[Authorize(Roles = $"{RoleNames.Employee},{RoleNames.HR},{RoleNames.Admin}")]
public class MyAttendanceController(
    ReportService reports,
    AttendanceDbContext db,
    AttendanceAggregator aggregator) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        // The ONLY source of the username is the signed-in identity. No request
        // parameter can change whose data is shown.
        var username = Normalize.Username(User.Identity?.Name);
        if (string.IsNullOrEmpty(username))
            return Forbid();

        var report = await reports.GetForUserAsync(username, from, to, ct);

        var dir = await db.DirectoryUsers.AsNoTracking()
            .Where(u => u.Username == username)
            .Select(u => new { u.DisplayName, u.EmployeeId, u.Department })
            .FirstOrDefaultAsync(ct);

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, aggregator.TimeZone));

        var upcoming = await db.Holidays.AsNoTracking()
            .Where(h => h.Date >= today)
            .OrderBy(h => h.Date)
            .Take(5)
            .ToListAsync(ct);

        var onDuty = await db.OnDutyRequests.AsNoTracking()
            .Where(o => o.Username == username)
            .OrderByDescending(o => o.Date)
            .Take(20)
            .ToListAsync(ct);

        return View(new MyAttendanceViewModel
        {
            Report = report,
            DisplayName = dir?.DisplayName ?? User.FindFirst("display_name")?.Value ?? username,
            EmployeeId = dir?.EmployeeId,
            Department = dir?.Department,
            HasHolidayList = upcoming.Count > 0 || await db.HolidayDocuments.AnyAsync(ct),
            UpcomingHolidays = upcoming,
            OnDutyRequests = onDuty
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ApplyOnDuty(DateOnly date, string reason, CancellationToken ct)
    {
        var username = Normalize.Username(User.Identity?.Name);
        if (string.IsNullOrEmpty(username))
            return Forbid();

        reason = (reason ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(reason))
        {
            TempData["Error"] = "Please enter a reason for the On-Duty request.";
            return RedirectToAction(nameof(Index));
        }

        if (reason.Length > 500)
            reason = reason[..500];

        var existing = await db.OnDutyRequests
            .FirstOrDefaultAsync(o => o.Username == username && o.Date == date, ct);

        if (existing is not null)
        {
            if (existing.Status == OnDutyStatus.Approved)
            {
                TempData["Error"] = $"On-Duty for {date:dd MMM yyyy} is already approved.";
                return RedirectToAction(nameof(Index));
            }

            existing.Reason = reason;
            existing.Status = OnDutyStatus.Pending;
            existing.RequestedUtc = DateTime.UtcNow;
            existing.ReviewedBy = null;
            existing.ReviewedUtc = null;
            existing.ReviewNote = null;
        }
        else
        {
            db.OnDutyRequests.Add(new OnDutyRequest
            {
                Username = username,
                Date = date,
                Reason = reason,
                Status = OnDutyStatus.Pending,
                RequestedUtc = DateTime.UtcNow
            });
        }

        await db.SaveChangesAsync(ct);
        TempData["Message"] = $"On-Duty request submitted for {date:dd MMM yyyy}. Waiting for HR/Admin approval.";
        return RedirectToAction(nameof(Index));
    }

    /// <summary>The holiday list, plus the uploaded PDF if one was attached.</summary>
    [HttpGet]
    public async Task<IActionResult> Holidays(CancellationToken ct)
    {
        var doc = await db.HolidayDocuments.AsNoTracking()
            .OrderByDescending(d => d.UploadedUtc)
            .Select(d => new HolidayDocument
            {
                Id = d.Id,
                FileName = d.FileName,
                SizeBytes = d.SizeBytes,
                UploadedUtc = d.UploadedUtc,
                Title = d.Title
            })
            .FirstOrDefaultAsync(ct);

        var list = await db.Holidays.AsNoTracking().OrderBy(h => h.Date).ToListAsync(ct);

        return View(new EmployeeHolidaysViewModel
        {
            Holidays = list,
            Document = doc,
            Today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, aggregator.TimeZone))
        });
    }

    /// <summary>
    /// Streams the holiday PDF itself. Inline so the browser renders it in the
    /// embedded viewer rather than forcing a download.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> HolidayPdf(CancellationToken ct)
    {
        var doc = await db.HolidayDocuments.AsNoTracking()
            .OrderByDescending(d => d.UploadedUtc)
            .FirstOrDefaultAsync(ct);

        if (doc is null || doc.Content.Length == 0)
            return NotFound();

        Response.Headers.ContentDisposition = $"inline; filename=\"{doc.FileName}\"";
        return File(doc.Content, doc.ContentType);
    }
}
