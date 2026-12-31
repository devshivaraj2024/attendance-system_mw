using System.ComponentModel.DataAnnotations;

namespace Attendance.Data.Entities;

/// <summary>
/// Canonical event types reported by agents. Persisted as strings so the raw
/// table stays readable to an operator running ad-hoc SQL.
/// </summary>
public static class EventTypes
{
    public const string Logon = "logon";
    public const string Lock = "lock";
    public const string Unlock = "unlock";
    public const string Logoff = "logoff";

    public static readonly string[] All = [Logon, Lock, Unlock, Logoff];

    public static bool IsValid(string? value) =>
        value is not null && Array.Exists(All, e => e.Equals(value, StringComparison.OrdinalIgnoreCase));

    /// <summary>Events that start a period of active presence.</summary>
    public static bool IsActiveStart(string value) =>
        value is Logon or Unlock;

    /// <summary>Events that end a period of active presence.</summary>
    public static bool IsActiveEnd(string value) =>
        value is Lock or Logoff;
}

public static class OperatingSystems
{
    public const string Windows = "windows";
    public const string Linux = "linux";

    public static readonly string[] All = [Windows, Linux];

    public static bool IsValid(string? value) =>
        value is not null && Array.Exists(All, e => e.Equals(value, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// A single raw session transition reported by an agent. Append-only: the
/// aggregation job reads from here and never mutates rows.
/// </summary>
public class AttendanceEvent
{
    public long Id { get; set; }

    /// <summary>sAMAccountName, normalised to lower-case without domain prefix.</summary>
    [MaxLength(256)]
    public string Username { get; set; } = string.Empty;

    [MaxLength(16)]
    public string EventType { get; set; } = string.Empty;

    /// <summary>When the event happened on the workstation, in UTC.</summary>
    public DateTime Timestamp { get; set; }

    [MaxLength(256)]
    public string MachineName { get; set; } = string.Empty;

    [MaxLength(16)]
    public string OS { get; set; } = string.Empty;

    /// <summary>When the central API accepted the event, in UTC. Differs from
    /// <see cref="Timestamp"/> when an agent flushes a queue after being offline.</summary>
    public DateTime ReceivedAt { get; set; }

    /// <summary>Agent that reported this event, if it is still enrolled.</summary>
    public int? AgentId { get; set; }
    public Agent? Agent { get; set; }

    /// <summary>
    /// Agent-generated idempotency key. Lets an agent safely re-send a queued
    /// event it is unsure was delivered without creating a duplicate row.
    /// </summary>
    [MaxLength(64)]
    public string? ClientEventId { get; set; }
}
