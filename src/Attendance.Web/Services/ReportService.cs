using System.Globalization;
using Attendance.Data;
using Attendance.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Attendance.Web.Services;

/// <summary>
/// Reads the rollup tables for the report UI and the exporters. Reports never
/// touch raw events — that is what the aggregator is for, and it keeps report
/// queries indexed and cheap regardless of event volume.
/// </summary>
public class ReportService(
    AttendanceDbContext db,
    AttendanceAggregator aggregator,
    IDirectoryService directory,
    IMemoryCache cache)
{
    /// <summary>Page size used when an export needs every matching row, not a page.</summary>
    private const int ExportPageSize = 100_000;

    private const string EmployeeCountCacheKey = "report:employee-count";

    /// <summary>Counting AD users is a directory round-trip; the headcount changes slowly, so cache it.</summary>
    private static readonly TimeSpan EmployeeCountTtl = TimeSpan.FromMinutes(15);

    private sealed record PeriodStats(
        List<ReportRow> Rows,
        int Total,
        int GrandTotal,
        int Present,
        int Partial,
        int Checkin,
        int Checkout,
        int CycleTotalDays = 0,
        int CycleHolidayDays = 0,
        int CycleWorkingDays = 0);

    // Note on "only AD accounts": each period query drops usernames the directory
    // sync marked inactive — local accounts (e.g. "madhan") not found in AD, and
    // disabled/departed AD users — via a NOT EXISTS subquery on DirectoryUsers.
    // A username with no directory row yet is kept, so a brand-new AD user is not
    // hidden before its first sync.

    public async Task<ReportResult> GetAsync(ReportQuery query, CancellationToken ct = default, bool forExport = false)
    {
        var tz = aggregator.TimeZone;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz));
        var (from, to) = query.ResolveRange(today);

        if (from > to) (from, to) = (to, from);

        var page = Math.Max(1, query.Page);
        var pageSize = forExport ? ExportPageSize : Math.Clamp(query.PageSize, 10, 500);

        // Usernames matching the employee/department filter. Resolved first so
        // each period query filters on an indexed Username set.
        var usernameFilter = await ResolveUsernameFilterAsync(query, ct);

        var stats = query.Period switch
        {
            ReportPeriod.Weekly => await GetWeeklyAsync(from, to, usernameFilter, page, pageSize, ct),
            ReportPeriod.Monthly => await GetMonthlyAsync(from, to, usernameFilter, page, pageSize, ct),
            ReportPeriod.Cycle => await GetCycleAsync(from, to, usernameFilter, page, pageSize, ct),
            _ => await GetDailyAsync(from, to, usernameFilter, page, pageSize, ct)
        };

        await AttachDirectoryInfoAsync(stats.Rows, ct);

        // Continuous serial number across pages (row 51 on page 2 is "No. 51").
        for (var i = 0; i < stats.Rows.Count; i++)
            stats.Rows[i].SerialNo = (page - 1) * pageSize + i + 1;

        var departments = await db.DirectoryUsers
            .AsNoTracking()
            .Where(u => u.Department != null && u.Department != "")
            .Select(u => u.Department!)
            .Distinct()
            .OrderBy(d => d)
            .ToListAsync(ct);

        return new ReportResult
        {
            Rows = stats.Rows,
            TotalRows = stats.Total,
            Page = page,
            PageSize = pageSize,
            Query = query,
            Departments = departments,
            RangeFrom = from,
            RangeTo = to,
            GrandTotalMinutes = stats.GrandTotal,
            TimeZoneDisplay = tz.Id,
            EmployeeCount = await GetEmployeeCountAsync(ct),
            CheckinCount = stats.Checkin,
            CheckoutCount = stats.Checkout,
            PresentCount = stats.Present,
            PartialCount = stats.Partial,
            CycleTotalDays = stats.CycleTotalDays,
            CycleHolidayDays = stats.CycleHolidayDays,
            CycleWorkingDays = stats.CycleWorkingDays
        };
    }

    /// <summary>
    /// A single employee's own daily attendance. Filters by EXACT username (the
    /// signed-in user), never a partial match, so an employee can only ever see
    /// themselves. No cross-user filters are accepted.
    /// </summary>
    public async Task<ReportResult> GetForUserAsync(string username, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        var tz = aggregator.TimeZone;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz));

        var f = from ?? today.AddDays(-29);   // default: last 30 days
        var t = to ?? today;
        if (f > t) (f, t) = (t, f);

        var uname = Normalize.Username(username);

        var q = db.DailyAttendance.AsNoTracking()
            .Where(d => d.Username == uname && d.Date >= f && d.Date <= t);

        var total = await q.CountAsync(ct);
        var grandTotal = total == 0 ? 0 : await q.SumAsync(d => d.TotalActiveMinutes, ct);
        var present = total == 0 ? 0 : await q.CountAsync(d => d.Status == Data.Entities.AttendanceStatus.Present, ct);
        var partial = total == 0 ? 0 : await q.CountAsync(d => d.Status == Data.Entities.AttendanceStatus.Partial, ct);
        var checkin = total == 0 ? 0 : await q.CountAsync(d => d.FirstLogon != null, ct);
        var checkout = total == 0 ? 0 : await q.CountAsync(d => d.LastLogoff != null, ct);

        var rows = await q
            .OrderByDescending(d => d.Date)
            .Select(d => new ReportRow
            {
                Username = d.Username,
                PeriodStart = d.Date,
                PeriodLabel = d.Date.ToString("ddd, dd MMM yyyy"),
                FirstLogon = d.FirstLogon,
                LastLogoff = d.LastLogoff,
                TotalActiveMinutes = d.TotalActiveMinutes,
                Status = d.Status,
                StillActive = d.StillActive,
                MachineCount = d.MachineCount
            })
            .ToListAsync(ct);

        await AttachDirectoryInfoAsync(rows, ct);
        for (var i = 0; i < rows.Count; i++) rows[i].SerialNo = i + 1;

        return new ReportResult
        {
            Rows = rows,
            TotalRows = total,
            Page = 1,
            PageSize = rows.Count,
            Query = new ReportQuery { Period = ReportPeriod.Daily, From = f, To = t },
            RangeFrom = f,
            RangeTo = t,
            GrandTotalMinutes = grandTotal,
            TimeZoneDisplay = tz.Id,
            EmployeeCount = -1,
            CheckinCount = checkin,
            CheckoutCount = checkout,
            PresentCount = present,
            PartialCount = partial
        };
    }

    /// <summary>Enabled AD user headcount, cached so every report load does not hit the directory.</summary>
    private async Task<int> GetEmployeeCountAsync(CancellationToken ct)
    {
        if (cache.TryGetValue(EmployeeCountCacheKey, out int cached))
            return cached;

        var count = await directory.CountEnabledUsersAsync(ct);

        // Cache a good answer; do not cache a failure (-1) so it retries next load.
        if (count >= 0)
            cache.Set(EmployeeCountCacheKey, count, EmployeeCountTtl);

        return count;
    }

    /// <summary>
    /// Returns null when no employee/department filter is set, meaning "all
    /// users" — distinct from an empty list, which means "filter matched nobody".
    /// </summary>
    private async Task<List<string>?> ResolveUsernameFilterAsync(ReportQuery query, CancellationToken ct)
    {
        var hasEmployee = !string.IsNullOrWhiteSpace(query.Employee);
        var hasDepartment = !string.IsNullOrWhiteSpace(query.Department);

        if (!hasEmployee && !hasDepartment) return null;

        var q = db.DirectoryUsers.AsNoTracking().AsQueryable();

        if (hasDepartment)
            q = q.Where(u => u.Department == query.Department);

        if (hasEmployee)
        {
            var term = query.Employee!.Trim();
            q = q.Where(u => u.Username.Contains(term) || (u.DisplayName != null && u.DisplayName.Contains(term)));
        }

        var matches = await q.Select(u => u.Username).ToListAsync(ct);

        // A user can have attendance rows before the directory cache has caught
        // up. If the filter is a plain username and matched nothing, fall back
        // to the literal term so the report is not misleadingly empty.
        if (matches.Count == 0 && hasEmployee && !hasDepartment)
        {
            var literal = Normalize.Username(query.Employee);
            if (await db.DailyAttendance.AnyAsync(d => d.Username == literal, ct))
                matches.Add(literal);
        }

        return matches;
    }

    private async Task<PeriodStats> GetDailyAsync(
        DateOnly from, DateOnly to, List<string>? usernames, int page, int pageSize, CancellationToken ct)
    {
        var q = db.DailyAttendance.AsNoTracking().Where(d => d.Date >= from && d.Date <= to);

        if (usernames is not null)
            q = q.Where(d => usernames.Contains(d.Username));

        // Only AD accounts: drop usernames marked not-an-active-AD-user (local accounts, disabled/departed).
        q = q.Where(d => !db.DirectoryUsers.Any(u => u.Username == d.Username && !u.IsActive));

        var total = await q.CountAsync(ct);
        var grandTotal = total == 0 ? 0 : await q.SumAsync(d => d.TotalActiveMinutes, ct);

        // Counts over the whole filtered set (not just the visible page), so the
        // summary cards reflect the full result the way the active-time total does.
        var present = total == 0 ? 0 : await q.CountAsync(d => d.Status == Data.Entities.AttendanceStatus.Present, ct);
        var partial = total == 0 ? 0 : await q.CountAsync(d => d.Status == Data.Entities.AttendanceStatus.Partial, ct);
        var checkin = total == 0 ? 0 : await q.CountAsync(d => d.FirstLogon != null, ct);
        var checkout = total == 0 ? 0 : await q.CountAsync(d => d.LastLogoff != null, ct);

        var rows = await q
            .OrderByDescending(d => d.Date).ThenBy(d => d.Username)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(d => new ReportRow
            {
                Username = d.Username,
                PeriodStart = d.Date,
                PeriodLabel = d.Date.ToString("yyyy-MM-dd"),
                FirstLogon = d.FirstLogon,
                LastLogoff = d.LastLogoff,
                TotalActiveMinutes = d.TotalActiveMinutes,
                Status = d.Status,
                StillActive = d.StillActive,
                MachineCount = d.MachineCount
            })
            .ToListAsync(ct);

        return new PeriodStats(rows, total, grandTotal, present, partial, checkin, checkout);
    }

    private async Task<PeriodStats> GetWeeklyAsync(
        DateOnly from, DateOnly to, List<string>? usernames, int page, int pageSize, CancellationToken ct)
    {
        var q = db.WeeklyAttendance.AsNoTracking().Where(w => w.WeekEnd >= from && w.WeekStart <= to);

        if (usernames is not null)
            q = q.Where(w => usernames.Contains(w.Username));

        q = q.Where(w => !db.DirectoryUsers.Any(u => u.Username == w.Username && !u.IsActive));

        var total = await q.CountAsync(ct);
        var grandTotal = total == 0 ? 0 : await q.SumAsync(w => w.TotalActiveMinutes, ct);

        // Weekly rows hold per-week day-counts, so the tallies sum those: total
        // present-days and partial-days across the filtered weeks. Check-ins =
        // days with any attendance.
        var present = total == 0 ? 0 : await q.SumAsync(w => w.DaysPresent, ct);
        var partial = total == 0 ? 0 : await q.SumAsync(w => w.DaysPartial, ct);
        var checkin = present + partial;
        var checkout = checkin;   // weekly rollups don't track per-day logoff separately

        var raw = await q
            .OrderByDescending(w => w.Year).ThenByDescending(w => w.WeekNumber).ThenBy(w => w.Username)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(w => new { w.Username, w.Year, w.WeekNumber, w.WeekStart, w.WeekEnd, w.TotalActiveMinutes, w.DaysPresent, w.DaysPartial })
            .ToListAsync(ct);

        var rows = raw.Select(w => new ReportRow
        {
            Username = w.Username,
            PeriodStart = w.WeekStart,
            // Readable date range instead of "2026-W30", e.g. "07 Jul - 13 Jul 2026".
            PeriodLabel = $"{w.WeekStart:dd MMM} - {w.WeekEnd:dd MMM yyyy}",
            TotalActiveMinutes = w.TotalActiveMinutes,
            DaysPresent = w.DaysPresent,
            DaysPartial = w.DaysPartial
        }).ToList();

        return new PeriodStats(rows, total, grandTotal, present, partial, checkin, checkout);
    }

    private async Task<PeriodStats> GetMonthlyAsync(
        DateOnly from, DateOnly to, List<string>? usernames, int page, int pageSize, CancellationToken ct)
    {
        var fromYear = from.Year; var fromMonth = from.Month;
        var toYear = to.Year; var toMonth = to.Month;

        // (Year, Month) compared as Year*12+Month so the range works across a
        // year boundary without a composite date column.
        var fromKey = fromYear * 12 + fromMonth;
        var toKey = toYear * 12 + toMonth;

        var q = db.MonthlyAttendance.AsNoTracking()
            .Where(m => m.Year * 12 + m.Month >= fromKey && m.Year * 12 + m.Month <= toKey);

        if (usernames is not null)
            q = q.Where(m => usernames.Contains(m.Username));

        q = q.Where(m => !db.DirectoryUsers.Any(u => u.Username == m.Username && !u.IsActive));

        var total = await q.CountAsync(ct);
        var grandTotal = total == 0 ? 0 : await q.SumAsync(m => m.TotalActiveMinutes, ct);

        var present = total == 0 ? 0 : await q.SumAsync(m => m.DaysPresent, ct);
        var partial = total == 0 ? 0 : await q.SumAsync(m => m.DaysPartial, ct);
        var checkin = present + partial;
        var checkout = checkin;   // monthly rollups don't track per-day logoff separately

        var raw = await q
            .OrderByDescending(m => m.Year).ThenByDescending(m => m.Month).ThenBy(m => m.Username)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(m => new { m.Username, m.Year, m.Month, m.TotalActiveMinutes, m.DaysPresent, m.DaysPartial })
            .ToListAsync(ct);

        var rows = raw.Select(m => new ReportRow
        {
            Username = m.Username,
            PeriodStart = new DateOnly(m.Year, m.Month, 1),
            // Readable month instead of "2026-07 (Jul)", e.g. "July 2026".
            PeriodLabel = new DateOnly(m.Year, m.Month, 1).ToString("MMMM yyyy"),
            TotalActiveMinutes = m.TotalActiveMinutes,
            DaysPresent = m.DaysPresent,
            DaysPartial = m.DaysPartial
        }).ToList();

        return new PeriodStats(rows, total, grandTotal, present, partial, checkin, checkout);
    }

    private async Task<PeriodStats> GetCycleAsync(
        DateOnly from, DateOnly to, List<string>? usernames, int page, int pageSize, CancellationToken ct)
    {
        var totalDays = to.DayNumber - from.DayNumber + 1;

        var holidayDates = (await db.Holidays.AsNoTracking()
            .Where(h => h.Date >= from && h.Date <= to)
            .Select(h => h.Date)
            .ToListAsync(ct))
            .ToHashSet();

        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (d.DayOfWeek == DayOfWeek.Sunday)
            {
                holidayDates.Add(d);
            }
            else if (d.DayOfWeek == DayOfWeek.Saturday)
            {
                var nthSaturday = (d.Day - 1) / 7 + 1;
                if (nthSaturday is 2 or 4)
                    holidayDates.Add(d);
            }
        }

        var holidayDays = holidayDates.Count;
        var workingDays = totalDays - holidayDays;

        var q = db.DailyAttendance.AsNoTracking().Where(d => d.Date >= from && d.Date <= to);

        if (usernames is not null)
            q = q.Where(d => usernames.Contains(d.Username));

        q = q.Where(d => !db.DirectoryUsers.Any(u => u.Username == d.Username && !u.IsActive));

        var dailyRows = await q
            .Select(d => new { d.Username, d.Date, d.TotalActiveMinutes, d.Status })
            .ToListAsync(ct);

        var grouped = dailyRows
            .GroupBy(d => d.Username, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var present = 0;
                var partial = 0;
                var workingPresent = 0;
                var workingPartial = 0;
                var holidayMinutes = 0;
                var workingMinutes = 0;

                foreach (var item in g)
                {
                    var isHoliday = holidayDates.Contains(item.Date);
                    if (isHoliday)
                        holidayMinutes += item.TotalActiveMinutes;
                    else
                        workingMinutes += item.TotalActiveMinutes;

                    if (item.Status == Data.Entities.AttendanceStatus.Present)
                    {
                        present++;
                        if (!isHoliday) workingPresent++;
                    }
                    else if (item.Status == Data.Entities.AttendanceStatus.Partial)
                    {
                        partial++;
                        if (!isHoliday) workingPartial++;
                    }
                }

                var totalMinutes = holidayMinutes + workingMinutes;
                var absent = Math.Max(0, workingDays - workingPresent - workingPartial);

                return new ReportRow
                {
                    Username = g.Key,
                    PeriodStart = from,
                    PeriodLabel = $"{from:dd-MMM-yyyy} - {to:dd-MMM-yyyy}",
                    TotalActiveMinutes = totalMinutes,
                    HolidayActiveMinutes = holidayMinutes,
                    WorkingDayActiveMinutes = workingMinutes,
                    DaysPresent = present,
                    DaysPartial = partial,
                    DaysAbsent = absent
                };
            })
            .OrderBy(r => r.Username, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var total = grouped.Count;
        var grandTotal = grouped.Sum(r => r.TotalActiveMinutes);
        var presentTotal = grouped.Sum(r => r.DaysPresent ?? 0);
        var partialTotal = grouped.Sum(r => r.DaysPartial ?? 0);
        var checkin = presentTotal + partialTotal;
        var checkout = checkin;

        var rows = grouped.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        return new PeriodStats(
            rows, total, grandTotal, presentTotal, partialTotal, checkin, checkout,
            CycleTotalDays: totalDays, CycleHolidayDays: holidayDays, CycleWorkingDays: workingDays);
    }

    /// <summary>Single batched lookup for display name and department, rather than one query per row.</summary>
    private async Task AttachDirectoryInfoAsync(List<ReportRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return;

        var usernames = rows.Select(r => r.Username).Distinct().ToList();

        var users = await db.DirectoryUsers
            .AsNoTracking()
            .Where(u => usernames.Contains(u.Username))
            .Select(u => new { u.Username, u.DisplayName, u.Department, u.EmployeeId })
            .ToListAsync(ct);

        var map = users.ToDictionary(u => u.Username, StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            if (map.TryGetValue(row.Username, out var u))
            {
                row.DisplayName = u.DisplayName;
                row.Department = u.Department;
                row.EmployeeId = u.EmployeeId;
            }
        }
    }

    /// <summary>Converts a stored UTC instant to the reporting time zone for display.</summary>
    public DateTime? ToLocal(DateTime? utc) =>
        utc is null ? null : TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc), aggregator.TimeZone);
}
