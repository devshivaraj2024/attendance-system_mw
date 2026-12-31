using System.ComponentModel.DataAnnotations;

namespace Attendance.Web.Options;

public class AggregationOptions
{
    public const string SectionName = "Aggregation";

    public bool Enabled { get; set; } = true;

    [Range(1, 1440)]
    public int IntervalMinutes { get; set; } = 10;

    /// <summary>
    /// Windows time zone id (e.g. "India Standard Time") or IANA id
    /// (e.g. "Asia/Kolkata") used to map UTC event timestamps onto local
    /// calendar dates. Empty uses the server's local zone.
    /// </summary>
    public string? TimeZone { get; set; }

    /// <summary>Active minutes at or above which a day counts as Present.</summary>
    [Range(1, 1440)]
    public int FullDayMinutes { get; set; } = 420;

    /// <summary>
    /// An interval left open by a missing lock/logoff (machine crashed, agent
    /// killed) is capped at this many minutes rather than running to midnight.
    /// Stops a forgotten unlocked workstation from booking a 24-hour day.
    /// </summary>
    [Range(1, 1440)]
    public int MaxOpenIntervalMinutes { get; set; } = 600;

    /// <summary>
    /// Safety net: every pass also re-checks this many days back regardless of
    /// the watermark, so late-arriving events from an agent that was offline
    /// still land in the rollups.
    /// </summary>
    [Range(0, 90)]
    public int LookbackDays { get; set; } = 7;
}
