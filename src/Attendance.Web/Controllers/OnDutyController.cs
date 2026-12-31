using Attendance.Data;
using Attendance.Data.Entities;
using Attendance.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Web.Controllers;

public class OnDutyAdminRow
{
    public int Id { get; set; }
    public string Username { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string? Department { get; set; }
    public DateOnly Date { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string Status { get; set; } = OnDutyStatus.Pending;
    public DateTime RequestedUtc { get; set; }
    public string? ReviewedBy { get; set; }
    public DateTime? ReviewedUtc { get; set; }
    public string? ReviewNote { get; set; }
}

public class OnDutyAdminViewModel
{
    public IReadOnlyList<OnDutyAdminRow> Pending { get; set; } = [];
    public IReadOnlyList<OnDutyAdminRow> History { get; set; } = [];
}

[Authorize(Roles = $"{RoleNames.HR},{RoleNames.Admin}")]
public class OnDutyController(
    AttendanceDbContext db,
    AttendanceAggregator aggregator,
    TimeProvider clock,
    ILogger<OnDutyController> logger) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var requests = await db.OnDutyRequests.AsNoTracking()
            .OrderByDescending(o => o.RequestedUtc)
            .Take(200)
            .ToListAsync(ct);

        var usernames = requests.Select(r => r.Username).Distinct().ToList();
        var dirMap = await db.DirectoryUsers.AsNoTracking()
            .Where(u => usernames.Contains(u.Username))
            .ToDictionaryAsync(u => u.Username, StringComparer.OrdinalIgnoreCase, ct);

        var rows = requests.Select(r =>
        {
            dirMap.TryGetValue(r.Username, out var u);
            return new OnDutyAdminRow
            {
                Id = r.Id,
                Username = r.Username,
                DisplayName = u?.DisplayName,
                Department = u?.Department,
                Date = r.Date,
                Reason = r.Reason,
                Status = r.Status,
                RequestedUtc = r.RequestedUtc,
                ReviewedBy = r.ReviewedBy,
                ReviewedUtc = r.ReviewedUtc,
                ReviewNote = r.ReviewNote
            };
        }).ToList();

        return View(new OnDutyAdminViewModel
        {
            Pending = rows.Where(r => r.Status == OnDutyStatus.Pending).OrderBy(r => r.Date).ToList(),
            History = rows.Where(r => r.Status != OnDutyStatus.Pending).ToList()
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Approve(int id, string? note, CancellationToken ct)
    {
        var req = await db.OnDutyRequests.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (req is null) return NotFound();

        req.Status = OnDutyStatus.Approved;
        req.ReviewedBy = User.Identity?.Name;
        req.ReviewedUtc = clock.GetUtcNow().UtcDateTime;
        req.ReviewNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();

        await db.SaveChangesAsync(ct);
        await aggregator.ApplyApprovedOnDutyAsync(req.Username, req.Date, ct);

        logger.LogInformation("Staff {Reviewer} approved On-Duty #{Id} for {User} on {Date}.",
            User.Identity?.Name, req.Id, req.Username, req.Date);

        TempData["Message"] = $"Approved On-Duty for {req.Username} on {req.Date:dd MMM yyyy} (marked Present).";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Reject(int id, string? note, CancellationToken ct)
    {
        var req = await db.OnDutyRequests.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (req is null) return NotFound();

        req.Status = OnDutyStatus.Rejected;
        req.ReviewedBy = User.Identity?.Name;
        req.ReviewedUtc = clock.GetUtcNow().UtcDateTime;
        req.ReviewNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();

        await db.SaveChangesAsync(ct);

        logger.LogInformation("Staff {Reviewer} rejected On-Duty #{Id} for {User} on {Date}.",
            User.Identity?.Name, req.Id, req.Username, req.Date);

        TempData["Message"] = $"Rejected On-Duty for {req.Username} on {req.Date:dd MMM yyyy}.";
        return RedirectToAction(nameof(Index));
    }
}
