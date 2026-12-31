namespace Attendance.Data.Entities;

/// <summary>
/// Single-row watermark for the aggregation job. Tracks the highest raw event
/// id already folded into the rollups, so each pass only reconsiders days that
/// received new events rather than rescanning history.
/// </summary>
public class AggregationState
{
    public int Id { get; set; }

    public long LastProcessedEventId { get; set; }

    public DateTime? LastRunUtc { get; set; }

    public DateTime? LastSuccessUtc { get; set; }

    /// <summary>Populated when the previous pass threw; cleared on success.</summary>
    public string? LastError { get; set; }

    /// <summary>Fixed id of the singleton row.</summary>
    public const int SingletonId = 1;
}
