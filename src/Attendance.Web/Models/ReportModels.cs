namespace Attendance.Web.Models;

public enum ReportPeriod
{
    Daily = 0,
    Weekly = 1,
    Monthly = 2,
    Cycle = 3
}

/// <summary>Filter state for a report screen. Round-trips through the query string.</summary>
public class ReportQuery
{
    public ReportPeriod Period { get; set; } = ReportPeriod.Daily;

    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }

    /// <summary>Partial match on username or display name.</summary>
    public string? Employee { get; set; }

    /// <summary>Exact match on the AD department attribute.</summary>
    public string? Department { get; set; }

    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;

    /// <summary>Fills in a sensible window when the user has not chosen one.</summary>
    public (DateOnly From, DateOnly To) ResolveRange(DateOnly today) => Period switch
    {
        ReportPeriod.Daily => (From ?? today.AddDays(-13), To ?? today),
        ReportPeriod.Weekly => (From ?? today.AddDays(-7 * 11), To ?? today),
        ReportPeriod.Monthly => (From ?? new DateOnly(today.Year, 1, 1), To ?? today),
        ReportPeriod.Cycle => (From ?? DefaultCycleFrom(today), To ?? DefaultCycleTo(today)),
        _ => (From ?? today.AddDays(-13), To ?? today)
    };

    private static DateOnly DefaultCycleFrom(DateOnly today)
    {
        var anchor = today.Day >= 26 ? today : today.AddMonths(-1);
        return new DateOnly(anchor.Year, anchor.Month, 26);
    }

    private static DateOnly DefaultCycleTo(DateOnly today) =>
        today.Day >= 26 ? today : new DateOnly(today.Year, today.Month, 25);
}

public class ReportRow
{
    /// <summary>Serial number within the report (1-based, continuous across pages). Set by the view/exporter.</summary>
    public int SerialNo { get; set; }

    public string Username { get; set; } = string.Empty;
    public string? DisplayName { get; set; }

    /// <summary>Employee ID from AD (the "description" attribute).</summary>
    public string? EmployeeId { get; set; }

    public string? Department { get; set; }

    /// <summary>Human-readable period label: a date, "2026-W29", or "2026-07".</summary>
    public string PeriodLabel { get; set; } = string.Empty;

    /// <summary>Sort key for the period; also the start date of the period.</summary>
    public DateOnly PeriodStart { get; set; }

    public DateTime? FirstLogon { get; set; }
    public DateTime? LastLogoff { get; set; }
    public int TotalActiveMinutes { get; set; }

    /// <summary>Daily only.</summary>
    public string? Status { get; set; }

    /// <summary>Daily only: the session is still open — the person is working now.</summary>
    public bool StillActive { get; set; }

    /// <summary>Weekly/monthly/cycle only.</summary>
    public int? DaysPresent { get; set; }
    public int? DaysPartial { get; set; }

    /// <summary>Cycle report only.</summary>
    public int? DaysAbsent { get; set; }
    public int? HolidayActiveMinutes { get; set; }
    public int? WorkingDayActiveMinutes { get; set; }

    public int? MachineCount { get; set; }

    public string ActiveHoursDisplay => $"{TotalActiveMinutes / 60}h {TotalActiveMinutes % 60:00}m";
    public static double ToDecimalHours(int minutes) => Math.Round(minutes / 60.0, 2);
}

public class ReportResult
{
    public IReadOnlyList<ReportRow> Rows { get; set; } = [];
    public int TotalRows { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalPages => PageSize <= 0 ? 1 : (int)Math.Ceiling(TotalRows / (double)PageSize);

    public ReportQuery Query { get; set; } = new();
    public IReadOnlyList<string> Departments { get; set; } = [];

    public DateOnly RangeFrom { get; set; }
    public DateOnly RangeTo { get; set; }

    public int GrandTotalMinutes { get; set; }
    public string TimeZoneDisplay { get; set; } = string.Empty;

    // --- Summary cards ---

    /// <summary>Enabled AD user accounts (the employee headcount). -1 if AD could not be queried.</summary>
    public int EmployeeCount { get; set; } = -1;

    /// <summary>Check-ins across the filtered result: rows where the person actually logged in.</summary>
    public int CheckinCount { get; set; }

    /// <summary>Checkouts across the filtered result: rows where the person logged off / has a departure.</summary>
    public int CheckoutCount { get; set; }

    /// <summary>Present tally across the filtered result (daily: rows Present; weekly/monthly: sum of present days).</summary>
    public int PresentCount { get; set; }

    /// <summary>Partial tally across the filtered result (daily: rows Partial; weekly/monthly: sum of partial days).</summary>
    public int PartialCount { get; set; }

    // --- Cycle calendar breakdown ---
    public int CycleTotalDays { get; set; }
    public int CycleHolidayDays { get; set; }
    public int CycleWorkingDays { get; set; }
}
