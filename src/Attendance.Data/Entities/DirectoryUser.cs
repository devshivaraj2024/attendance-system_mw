using System.ComponentModel.DataAnnotations;

namespace Attendance.Data.Entities;

/// <summary>
/// Cached projection of an AD user. Exists so reports can filter and group by
/// department without an LDAP round-trip per row, and so a departed employee's
/// history still renders a display name after their AD account is gone.
/// </summary>
public class DirectoryUser
{
    public int Id { get; set; }

    [MaxLength(256)]
    public string Username { get; set; } = string.Empty;

    [MaxLength(256)]
    public string? DisplayName { get; set; }

    /// <summary>Employee ID, read from the AD "description" attribute.</summary>
    [MaxLength(128)]
    public string? EmployeeId { get; set; }

    [MaxLength(256)]
    public string? Department { get; set; }

    [MaxLength(256)]
    public string? Title { get; set; }

    [MaxLength(320)]
    public string? Email { get; set; }

    /// <summary>False once the account is disabled or missing in AD.</summary>
    public bool IsActive { get; set; } = true;

    public DateTime LastSyncedUtc { get; set; }
}
