using System.ComponentModel.DataAnnotations;

namespace Attendance.Data.Entities;

public static class OnDutyStatus
{
    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
}

/// <summary>
/// Employee-submitted On-Duty request for a specific date (e.g. client site or field work).
/// Once approved by HR/Admin, the day is marked Present in attendance rollups.
/// </summary>
public class OnDutyRequest
{
    public int Id { get; set; }

    [MaxLength(256)]
    public string Username { get; set; } = string.Empty;

    public DateOnly Date { get; set; }

    [MaxLength(500)]
    public string Reason { get; set; } = string.Empty;

    [MaxLength(32)]
    public string Status { get; set; } = OnDutyStatus.Pending;

    public DateTime RequestedUtc { get; set; }

    [MaxLength(256)]
    public string? ReviewedBy { get; set; }

    public DateTime? ReviewedUtc { get; set; }

    [MaxLength(500)]
    public string? ReviewNote { get; set; }
}
