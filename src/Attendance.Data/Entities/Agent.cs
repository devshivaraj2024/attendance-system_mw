using System.ComponentModel.DataAnnotations;

namespace Attendance.Data.Entities;

/// <summary>
/// One row per enrolled workstation agent. The API key is stored only as a
/// PBKDF2 hash; <see cref="KeyId"/> is the plaintext lookup handle so a
/// presented key can be matched without scanning every row.
/// </summary>
public class Agent
{
    public int Id { get; set; }

    [MaxLength(256)]
    public string MachineName { get; set; } = string.Empty;

    /// <summary>Last AD user seen on this machine. Informational only.</summary>
    [MaxLength(256)]
    public string? Username { get; set; }

    [MaxLength(16)]
    public string OS { get; set; } = string.Empty;

    /// <summary>Public, non-secret portion of the API key, used to locate this row.</summary>
    [MaxLength(32)]
    public string KeyId { get; set; } = string.Empty;

    /// <summary>PBKDF2-SHA256 hash of the key secret.</summary>
    [MaxLength(128)]
    public string ApiKeyHash { get; set; } = string.Empty;

    [MaxLength(64)]
    public string ApiKeySalt { get; set; } = string.Empty;

    public DateTime EnrolledAt { get; set; }
    public DateTime? LastSeen { get; set; }

    /// <summary>Set false to revoke an agent without deleting its event history.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Bumped on every key rotation; surfaced in the admin panel.</summary>
    public int KeyVersion { get; set; } = 1;

    public DateTime? KeyRotatedAt { get; set; }

    [MaxLength(64)]
    public string? AgentVersion { get; set; }

    public ICollection<AttendanceEvent> Events { get; set; } = new List<AttendanceEvent>();
}
