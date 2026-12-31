using Attendance.Data;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Web.Services;

/// <summary>
/// Combines AD group membership with the AppUsers override table.
///
/// Precedence: AD group membership grants a role; an enabled override row also
/// grants one; a disabled override row *revokes* it even when the AD group says
/// otherwise. Deny beating grant is deliberate — it is the only lever an admin
/// has to cut access faster than an AD group change replicates.
/// </summary>
public class RoleResolver(AttendanceDbContext db, IDirectoryService directory, ILogger<RoleResolver> logger)
{
    public async Task<IReadOnlyList<string>> ResolveAsync(
        string username,
        IReadOnlyList<string> groupRoles,
        CancellationToken ct = default)
    {
        var name = Normalize.Username(username);
        var effective = new HashSet<string>(groupRoles, StringComparer.OrdinalIgnoreCase);

        var overrides = await db.AppUsers
            .AsNoTracking()
            .Where(u => u.Username == name)
            .ToListAsync(ct);

        foreach (var o in overrides)
        {
            if (o.Enabled)
                effective.Add(o.RoleName);
            else
                effective.Remove(o.RoleName);
        }

        if (overrides.Count > 0)
        {
            logger.LogInformation(
                "Role overrides applied for {User}: AD groups gave [{Group}], effective [{Effective}]",
                name, string.Join(",", groupRoles), string.Join(",", effective));
        }

        return effective.ToList();
    }

    /// <summary>Resolves roles from scratch (AD lookup + overrides), for admin screens.</summary>
    public async Task<IReadOnlyList<string>> ResolveFromDirectoryAsync(string username, CancellationToken ct = default)
    {
        var groupRoles = await directory.GetGroupRolesAsync(username, ct);
        return await ResolveAsync(username, groupRoles, ct);
    }
}
