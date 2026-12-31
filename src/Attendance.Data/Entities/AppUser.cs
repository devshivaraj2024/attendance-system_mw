using System.ComponentModel.DataAnnotations;

namespace Attendance.Data.Entities;

public static class RoleNames
{
    public const string Admin = "Admin";
    public const string HR = "HR";

    /// <summary>
    /// Baseline role granted to every authenticated AD user at login. Grants the
    /// self-service view (own attendance + holidays) and nothing else. Not
    /// assignable via the override table, so it is excluded from <see cref="All"/>.
    /// </summary>
    public const string Employee = "Employee";

    /// <summary>Roles an admin can assign via the override table.</summary>
    public static readonly string[] All = [Admin, HR];
}

/// <summary>Role definition. Seeded with Admin and HR; not user-editable.</summary>
public class AppRole
{
    [MaxLength(32)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(256)]
    public string Description { get; set; } = string.Empty;

    public ICollection<AppUser> Users { get; set; } = new List<AppUser>();
}

/// <summary>
/// Application-level role override. AD group membership is the primary source
/// of roles; a row here grants (or, when <see cref="Enabled"/> is false, denies)
/// a role regardless of group membership. Use for contractors who should not be
/// in an AD group, or to lock out an account faster than AD replication.
/// </summary>
public class AppUser
{
    public int Id { get; set; }

    [MaxLength(256)]
    public string Username { get; set; } = string.Empty;

    [MaxLength(32)]
    public string RoleName { get; set; } = string.Empty;
    public AppRole? Role { get; set; }

    /// <summary>False denies the role even if AD group membership would grant it.</summary>
    public bool Enabled { get; set; } = true;

    [MaxLength(512)]
    public string? Note { get; set; }

    public DateTime CreatedUtc { get; set; }

    [MaxLength(256)]
    public string? CreatedBy { get; set; }
}
