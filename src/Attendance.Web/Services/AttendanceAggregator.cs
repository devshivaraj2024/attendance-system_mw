using System.Globalization;
using Attendance.Data;
using Attendance.Data.Entities;
using Attendance.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Attendance.Web.Services;

/// <summary>
/// Folds raw <see cref="AttendanceEvent"/> rows into the daily/weekly/monthly
/// rollup tables.
///
/// The whole design is idempotent: a touched (user, day) is always recomputed
/// from raw events rather than incrementally adjusted, so re-running the pass,
/// running two passes concurrently, or replaying after a crash all converge on
/// the same answer. Raw events are never mutated.
/// </summary>
public class AttendanceAggregator(
    AttendanceDbContext db,
    IOptions<AggregationOptions> options,
    TimeProvider clock,
    ILogger<AttendanceAggregator> logger)
{
    private readonly AggregationOptions _opt = options.Value;

    /// <summary>
    /// Replay window before the target day. An interval left open overnight is
    /// capped at MaxOpenIntervalMinutes (<= 24h), so one day of lookbehind is
    /// always enough to pick up a session that started the previous evening.
    /// </summary>
    private static readonly TimeSpan Lookbehind = TimeSpan.FromDays(1);

    public TimeZoneInfo TimeZone => ResolveTimeZone(_opt.TimeZone);

    public record RunSummary(int DaysRecomputed, int WeeksRecomputed, int MonthsRecomputed, long HighWatermark);

    public async Task<RunSummary> RunAsync(CancellationToken ct = default)
    {
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var tz = TimeZone;

        var state = await db.AggregationState.FirstOrDefaultAsync(s => s.Id == AggregationState.SingletonId, ct);
        if (state is null)
        {
            state = new AggregationState { Id = AggregationState.SingletonId, LastProcessedEventId = 0 };
            db.AggregationState.Add(state);
        }

        var watermark = state.LastProcessedEventId;
        var maxEventId = await db.AttendanceEvents.MaxAsync(e => (long?)e.Id, ct) ?? 0;

        // Two sources of work:
        //  1. Anything newer than the watermark — the normal path.
        //  2. Every (user, day) with events inside the lookback window, re-checked
        //     unconditionally. This is what keeps *today* correct: a user still
        //     logged on has an open interval whose length grows with wall-clock
        //     time, so the day must be recomputed even when no new event arrived.
        //     It also self-heals days that a previous crashed pass left stale.
        var lookbackCutoff = nowUtc.AddDays(-_opt.LookbackDays);

        var candidates = await db.AttendanceEvents
            .AsNoTracking()
            .Where(e => e.Id > watermark || e.Timestamp >= lookbackCutoff)
            .Select(e => new { e.Username, e.Timestamp })
            .ToListAsync(ct);

        // Group into local calendar days. Done in memory because the UTC->local
        // mapping is a DST-aware .NET call the provider cannot translate.
        var touchedDays = candidates
            .Select(e => (e.Username, Date: ToLocalDate(e.Timestamp, tz)))
            .Distinct()
            .ToList();

        if (touchedDays.Count == 0)
        {
            state.LastRunUtc = nowUtc;
            state.LastSuccessUtc = nowUtc;
            state.LastError = null;
            state.LastProcessedEventId = maxEventId;
            await db.SaveChangesAsync(ct);
            return new RunSummary(0, 0, 0, maxEventId);
        }

        logger.LogInformation("Aggregating {Count} (user, day) pairs above watermark {Watermark}.", touchedDays.Count, watermark);

        foreach (var (username, date) in touchedDays)
            await RecomputeDayAsync(username, date, tz, nowUtc, ct);

        await db.SaveChangesAsync(ct);

        var touchedWeeks = touchedDays
            .Select(d => (d.Username, Year: ISOWeek.GetYear(d.Date.ToDateTime(TimeOnly.MinValue)), Week: ISOWeek.GetWeekOfYear(d.Date.ToDateTime(TimeOnly.MinValue))))
            .Distinct()
            .ToList();

        foreach (var (username, year, week) in touchedWeeks)
            await RecomputeWeekAsync(username, year, week, nowUtc, ct);

        var touchedMonths = touchedDays
            .Select(d => (d.Username, d.Date.Year, d.Date.Month))
            .Distinct()
            .ToList();

        foreach (var (username, year, month) in touchedMonths)
            await RecomputeMonthAsync(username, year, month, nowUtc, ct);

        state.LastProcessedEventId = maxEventId;
        state.LastRunUtc = nowUtc;
        state.LastSuccessUtc = nowUtc;
        state.LastError = null;

        await db.SaveChangesAsync(ct);

        return new RunSummary(touchedDays.Count, touchedWeeks.Count, touchedMonths.Count, maxEventId);
    }

    private async Task RecomputeDayAsync(string username, DateOnly date, TimeZoneInfo tz, DateTime nowUtc, CancellationToken ct)
    {
        var (dayStartUtc, dayEndUtc) = LocalDayBoundsUtc(date, tz);

        // Replay from a day earlier so a session opened the previous evening is
        // seen; intervals get clamped to the day window afterwards.
        var events = await db.AttendanceEvents
            .AsNoTracking()
            .Where(e => e.Username == username
                        && e.Timestamp >= dayStartUtc - Lookbehind
                        && e.Timestamp < dayEndUtc)
            .OrderBy(e => e.Timestamp).ThenBy(e => e.Id)
            .Select(e => new { e.Timestamp, e.EventType, e.MachineName })
            .ToListAsync(ct);

        // Only events that fall inside this local day count towards it. The
        // span model measures presence from the first login to the final
        // departure, so previous-day replay is not needed.
        var inDay = events.Where(e => e.Timestamp >= dayStartUtc && e.Timestamp < dayEndUtc).ToList();

        // ---------------------------------------------------------------------
        // Presence-span model (per business rule):
        //   active time = last logoff / lock / shutdown of the day
        //                 minus the first logon of the day.
        //
        // The whole day's window counts as presence -- lunch and short breaks
        // are NOT deducted, because the workday policy already allows for them
        // (a 9.5h day includes ~1h of breaks) and the "full day" threshold is
        // set below the scheduled length to absorb them. Locking mid-day does
        // not shorten the day; only the *final* departure closes it.
        // ---------------------------------------------------------------------

        // Check-in = the first logon OR unlock of the day.
        //
        // Unlock counts because a great many people never log off: they leave the
        // session running overnight and simply unlock the screen next morning, and
        // RDP/RustDesk users reconnect to an existing session (which arrives as an
        // unlock, not a logon). Requiring a logon marked all of those people Absent
        // for a full day they actually worked.
        var firstLogon = inDay
            .Where(e => e.EventType == EventTypes.Logon || e.EventType == EventTypes.Unlock)
            .Select(e => (DateTime?)e.Timestamp)
            .DefaultIfEmpty(null)
            .Min();

        int totalMinutes;
        DateTime? lastDeparture = null;
        var stillActive = false;

        if (inDay.Count == 0 || firstLogon is null)
        {
            // No login today -> nothing to measure.
            totalMinutes = 0;
        }
        else
        {
            var dayStart = firstLogon.Value;

            // A lock or logoff is a "departure". Shutdown arrives as a logoff
            // (the OS ends the session), so it is covered here too.
            lastDeparture = inDay
                .Where(e => e.EventType == EventTypes.Logoff || e.EventType == EventTypes.Lock)
                .Select(e => (DateTime?)e.Timestamp)
                .DefaultIfEmpty(null)
                .Max();

            // Still present if the very last event of the day re-opened the
            // session (a logon or unlock with nothing after it). In that case
            // the day is still running, so measure up to now -- bounded by the
            // open-session cap and the end of the day so a machine left on does
            // not book an impossible span.
            var lastEvent = inDay[^1];
            var stillPresent = lastEvent.EventType is EventTypes.Logon or EventTypes.Unlock;

            // "Working now" only while the day is still running.
            stillActive = stillPresent && nowUtc < dayEndUtc;

            DateTime end;
            if (stillPresent)
                // Session never closed: run to now, but NEVER past the end of this
                // day. A day left open ends at 23:59:59 and stops there; the next
                // day starts fresh from that day's own first login/unlock, so a
                // session can never span midnight or inflate two days.
                end = Min(nowUtc, dayEndUtc);
            else
                // Trust a real departure timestamp; only clamp to the day.
                end = Min(lastDeparture ?? dayStart, dayEndUtc);

            totalMinutes = (int)Math.Max(0, Math.Round((end - dayStart).TotalMinutes));
        }

        var status = totalMinutes >= _opt.FullDayMinutes ? AttendanceStatus.Present
            : totalMinutes > 0 ? AttendanceStatus.Partial
            : AttendanceStatus.Absent;

        var isApprovedOnDuty = await db.OnDutyRequests.AsNoTracking()
            .AnyAsync(r => r.Username == username && r.Date == date && r.Status == OnDutyStatus.Approved, ct);

        if (isApprovedOnDuty)
        {
            totalMinutes = Math.Max(totalMinutes, _opt.FullDayMinutes);
            status = AttendanceStatus.Present;
        }

        var row = await db.DailyAttendance.FirstOrDefaultAsync(d => d.Username == username && d.Date == date, ct);
        if (row is null)
        {
            row = new DailyAttendance { Username = username, Date = date };
            db.DailyAttendance.Add(row);
        }

        row.FirstLogon = firstLogon;
        row.LastLogoff = lastDeparture;          // last logoff / lock / shutdown of the day
        row.TotalActiveMinutes = totalMinutes;
        row.Status = status;
        row.StillActive = stillActive;           // session still open = "working now"
        row.MachineCount = inDay.Select(e => e.MachineName).Distinct().Count();
        row.ComputedAt = nowUtc;
    }

    /// <summary>
    /// Immediately marks a date Present in daily/weekly/monthly rollups when an
    /// On-Duty request is approved, without waiting for the next background pass.
    /// </summary>
    public async Task ApplyApprovedOnDutyAsync(string username, DateOnly date, CancellationToken ct = default)
    {
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var uname = Normalize.Username(username);

        var row = await db.DailyAttendance.FirstOrDefaultAsync(d => d.Username == uname && d.Date == date, ct);
        if (row is null)
        {
            row = new DailyAttendance { Username = uname, Date = date };
            db.DailyAttendance.Add(row);
        }

        row.TotalActiveMinutes = Math.Max(row.TotalActiveMinutes, _opt.FullDayMinutes);
        row.Status = AttendanceStatus.Present;
        row.ComputedAt = nowUtc;

        await db.SaveChangesAsync(ct);

        var dt = date.ToDateTime(TimeOnly.MinValue);
        await RecomputeWeekAsync(uname, ISOWeek.GetYear(dt), ISOWeek.GetWeekOfYear(dt), nowUtc, ct);
        await RecomputeMonthAsync(uname, date.Year, date.Month, nowUtc, ct);
    }

    private async Task RecomputeWeekAsync(string username, int year, int week, DateTime nowUtc, CancellationToken ct)
    {
        var weekStart = DateOnly.FromDateTime(ISOWeek.ToDateTime(year, week, DayOfWeek.Monday));
        var weekEnd = weekStart.AddDays(6);

        var days = await db.DailyAttendance
            .AsNoTracking()
            .Where(d => d.Username == username && d.Date >= weekStart && d.Date <= weekEnd)
            .Select(d => new { d.Status, d.TotalActiveMinutes })
            .ToListAsync(ct);

        var row = await db.WeeklyAttendance
            .FirstOrDefaultAsync(w => w.Username == username && w.Year == year && w.WeekNumber == week, ct);

        if (row is null)
        {
            row = new WeeklyAttendance { Username = username, Year = year, WeekNumber = week };
            db.WeeklyAttendance.Add(row);
        }

        row.WeekStart = weekStart;
        row.WeekEnd = weekEnd;
        row.DaysPresent = days.Count(d => d.Status == AttendanceStatus.Present);
        row.DaysPartial = days.Count(d => d.Status == AttendanceStatus.Partial);
        row.TotalActiveMinutes = days.Sum(d => d.TotalActiveMinutes);
        row.ComputedAt = nowUtc;

        await db.SaveChangesAsync(ct);
    }

    private async Task RecomputeMonthAsync(string username, int year, int month, DateTime nowUtc, CancellationToken ct)
    {
        var monthStart = new DateOnly(year, month, 1);
        var monthEnd = monthStart.AddMonths(1).AddDays(-1);

        var days = await db.DailyAttendance
            .AsNoTracking()
            .Where(d => d.Username == username && d.Date >= monthStart && d.Date <= monthEnd)
            .Select(d => new { d.Status, d.TotalActiveMinutes })
            .ToListAsync(ct);

        var row = await db.MonthlyAttendance
            .FirstOrDefaultAsync(m => m.Username == username && m.Year == year && m.Month == month, ct);

        if (row is null)
        {
            row = new MonthlyAttendance { Username = username, Year = year, Month = month };
            db.MonthlyAttendance.Add(row);
        }

        row.DaysPresent = days.Count(d => d.Status == AttendanceStatus.Present);
        row.DaysPartial = days.Count(d => d.Status == AttendanceStatus.Partial);
        row.TotalActiveMinutes = days.Sum(d => d.TotalActiveMinutes);
        row.ComputedAt = nowUtc;

        await db.SaveChangesAsync(ct);
    }

    /// <summary>Sums a set of intervals as a union, so overlap across machines is counted once.</summary>
    internal static double UnionMinutes(IReadOnlyList<(DateTime Start, DateTime End)> sorted)
    {
        double total = 0;
        DateTime? curStart = null, curEnd = null;

        foreach (var (start, end) in sorted)
        {
            if (curStart is null)
            {
                curStart = start; curEnd = end;
                continue;
            }

            if (start <= curEnd)
            {
                if (end > curEnd) curEnd = end;
            }
            else
            {
                total += (curEnd!.Value - curStart.Value).TotalMinutes;
                curStart = start; curEnd = end;
            }
        }

        if (curStart is not null)
            total += (curEnd!.Value - curStart.Value).TotalMinutes;

        return total;
    }

    internal static DateOnly ToLocalDate(DateTime utc, TimeZoneInfo tz) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz));

    /// <summary>UTC half-open bounds [start, end) of a local calendar date.</summary>
    internal static (DateTime StartUtc, DateTime EndUtc) LocalDayBoundsUtc(DateOnly date, TimeZoneInfo tz)
    {
        var localStart = date.ToDateTime(TimeOnly.MinValue);
        var localEnd = date.AddDays(1).ToDateTime(TimeOnly.MinValue);

        return (ToUtc(localStart, tz), ToUtc(localEnd, tz));
    }

    private static DateTime ToUtc(DateTime local, TimeZoneInfo tz)
    {
        // On a spring-forward DST boundary, local midnight can be a time that
        // never existed. ConvertTimeToUtc throws on those; nudge forward to the
        // first real instant instead of failing the whole pass.
        if (tz.IsInvalidTime(local))
            local = local.AddHours(1);

        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), tz);
    }

    /// <summary>Accepts a Windows id or an IANA id, so the same config works either side of a migration.</summary>
    internal static TimeZoneInfo ResolveTimeZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return TimeZoneInfo.Local;

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (TimeZoneNotFoundException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windowsId) && windowsId is not null)
                return TimeZoneInfo.FindSystemTimeZoneById(windowsId);

            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var ianaId) && ianaId is not null)
                return TimeZoneInfo.FindSystemTimeZoneById(ianaId);

            throw;
        }
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}
