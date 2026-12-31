using System.ComponentModel.DataAnnotations;

namespace Attendance.Web.Models;

/// <summary>
/// The wire contract both agents post. Kept deliberately small and stable —
/// the Windows and Linux agents each hand-roll this shape, so changing it
/// means redeploying every workstation.
/// </summary>
public class AttendanceEventDto
{
    [Required(AllowEmptyStrings = false)]
    [MaxLength(256)]
    public string Username { get; set; } = string.Empty;

    /// <summary>logon | lock | unlock | logoff</summary>
    [Required(AllowEmptyStrings = false)]
    [MaxLength(16)]
    public string EventType { get; set; } = string.Empty;

    /// <summary>
    /// When it happened on the workstation. Agents send ISO-8601 with an offset;
    /// the server converts to UTC. A value without an offset is assumed UTC.
    /// </summary>
    [Required]
    public DateTimeOffset Timestamp { get; set; }

    [Required(AllowEmptyStrings = false)]
    [MaxLength(256)]
    public string MachineName { get; set; } = string.Empty;

    /// <summary>windows | linux</summary>
    [Required(AllowEmptyStrings = false)]
    [MaxLength(16)]
    public string OS { get; set; } = string.Empty;

    /// <summary>
    /// Optional agent-generated idempotency key. An agent that is unsure whether
    /// a queued event was delivered can safely re-send it with the same id.
    /// </summary>
    [MaxLength(64)]
    public string? ClientEventId { get; set; }
}

public class AttendanceEventBatchDto
{
    [Required]
    public List<AttendanceEventDto> Events { get; set; } = [];
}

public class IngestResultDto
{
    public int Accepted { get; set; }
    public int Duplicates { get; set; }
    public int Rejected { get; set; }
    public List<string> Errors { get; set; } = [];
}

public class EnrollRequestDto
{
    /// <summary>Shared install key from Agents:InstallKey.</summary>
    [Required(AllowEmptyStrings = false)]
    public string InstallKey { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    [MaxLength(256)]
    public string MachineName { get; set; } = string.Empty;

    /// <summary>windows | linux</summary>
    [Required(AllowEmptyStrings = false)]
    [MaxLength(16)]
    public string OS { get; set; } = string.Empty;

    [MaxLength(64)]
    public string? AgentVersion { get; set; }
}

public class EnrollResponseDto
{
    /// <summary>The per-machine key. Returned exactly once and never recoverable afterwards.</summary>
    public string ApiKey { get; set; } = string.Empty;

    public string KeyId { get; set; } = string.Empty;
    public int AgentId { get; set; }
    public string MachineName { get; set; } = string.Empty;
}
