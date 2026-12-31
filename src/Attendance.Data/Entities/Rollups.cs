using System.ComponentModel.DataAnnotations;

namespace Attendance.Data.Entities;

public static class AttendanceStatus
{
    /// <summary>Active time met or exceeded the configured full-day threshold.</summary>
    public const string Present = "Present";

    /// <summary>Some activity, but below the full-day threshold.</summary>
    public const string Partial = "Partial";

    /// <summary>No events at all for this user on this date.</summary>
    public const string Absent = "Absent";
}

/// <summary>
/// Per-user, per-day rollup. Fully recomputed from raw events whenever the day
/// is touched, so it is always safe to re-run the aggregator.
/// </summary>
public class DailyAttendance
{
    public long Id { get; set; }

    [MaxLength(256)]
    public string Username { get; set; } = string.Empty;

    /// <summary>Local calendar date the activity is attributed to.</summary>
    public DateOnly Date { get; set; }

    public DateTime? FirstLogon { get; set; }
    public DateTime? LastLogoff { get; set; }

    public int TotalActiveMinutes { get; set; }

    [MaxLength(16)]
    public string Status { get; set; } = AttendanceStatus.Absent;

    /// <summary>
    /// True when the session is still open (the last event of the day was a
    /// login/unlock with no closing lock/logoff after it) — i.e. the person is
    /// currently working. Lets the report show "working now" instead of a
    /// misleading last-logoff for RDP/SSH/RustDesk users who are still connected.
    /// </summary>
    public bool StillActive { get; set; }

    /// <summary>Distinct machines the user was active on that day.</summary>
    public int MachineCount { get; set; }

    public DateTime ComputedAt { get; set; }
}

/// <summary>Per-user, per-ISO-week rollup, derived from <see cref="DailyAttendance"/>.</summary>
public class WeeklyAttendance
{
    public long Id { get; set; }

    [MaxLength(256)]
    public string Username { get; set; } = string.Empty;

    /// <summary>ISO-8601 week-numbering year (may differ from WeekStart.Year at year boundaries).</summary>
    public int Year { get; set; }

    /// <summary>ISO-8601 week number, 1-53.</summary>
    public int WeekNumber { get; set; }

    public DateOnly WeekStart { get; set; }
    public DateOnly WeekEnd { get; set; }

    public int DaysPresent { get; set; }
    public int DaysPartial { get; set; }
    public int TotalActiveMinutes { get; set; }

    public DateTime ComputedAt { get; set; }
}

/// <summary>Per-user, per-calendar-month rollup, derived from <see cref="DailyAttendance"/>.</summary>
public class MonthlyAttendance
{
    public long Id { get; set; }

    [MaxLength(256)]
    public string Username { get; set; } = string.Empty;

    public int Year { get; set; }

    /// <summary>1-12.</summary>
    public int Month { get; set; }

    public int DaysPresent { get; set; }
    public int DaysPartial { get; set; }
    public int TotalActiveMinutes { get; set; }

    public DateTime ComputedAt { get; set; }
}
