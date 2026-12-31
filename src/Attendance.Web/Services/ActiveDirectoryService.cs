using System.DirectoryServices;
using System.DirectoryServices.AccountManagement;
using System.DirectoryServices.Protocols;
using Attendance.Data.Entities;
using Attendance.Web.Options;
using Microsoft.Extensions.Options;

namespace Attendance.Web.Services;

/// <summary>
/// AD implementation backed by System.DirectoryServices.AccountManagement.
/// All domain/OU/group values come from <see cref="ActiveDirectoryOptions"/>.
/// </summary>
public class ActiveDirectoryService(
    IOptions<ActiveDirectoryOptions> options,
    ILogger<ActiveDirectoryService> logger) : IDirectoryService
{
    private readonly ActiveDirectoryOptions _ad = options.Value;

    private PrincipalContext CreateContext()
    {
        try
        {
            // Container scopes searches to an OU when configured; null means whole domain.
            return string.IsNullOrWhiteSpace(_ad.Container)
                ? new PrincipalContext(ContextType.Domain, _ad.Domain, _ad.ServiceAccountUsername, _ad.ServiceAccountPassword)
                : new PrincipalContext(ContextType.Domain, _ad.Domain, _ad.Container, _ad.ServiceAccountUsername, _ad.ServiceAccountPassword);
        }
        catch (Exception ex) when (ex is PrincipalServerDownException or DirectoryServicesCOMException or LdapException)
        {
            throw new DirectoryUnavailableException(
                $"Cannot bind to domain '{_ad.Domain}' as service account '{_ad.ServiceAccountUsername}'.", ex);
        }
    }

    public Task<DirectoryAuthResult> AuthenticateAsync(string username, string password, CancellationToken ct = default)
        => Task.Run(() =>
        {
            var samAccountName = Normalize.Username(username);

            if (string.IsNullOrWhiteSpace(samAccountName) || string.IsNullOrEmpty(password))
                return DirectoryAuthResult.Fail("Username and password are required.");

            using var ctx = CreateContext();

            bool valid;
            try
            {
                // Negotiate keeps the credential off the wire in cleartext even
                // if the LDAP channel itself is not TLS-protected.
                valid = ctx.ValidateCredentials(samAccountName, password, ContextOptions.Negotiate);
            }
            catch (Exception ex) when (ex is PrincipalServerDownException or DirectoryServicesCOMException)
            {
                throw new DirectoryUnavailableException($"Domain '{_ad.Domain}' is unreachable during credential validation.", ex);
            }

            if (!valid)
            {
                logger.LogInformation("Credential validation failed for {Username}", samAccountName);
                return DirectoryAuthResult.Fail("Invalid username or password.");
            }

            using var principal = UserPrincipal.FindByIdentity(ctx, IdentityType.SamAccountName, samAccountName);
            if (principal is null)
                return DirectoryAuthResult.Fail("Account authenticated but could not be read from the directory.");

            if (principal.Enabled == false)
                return DirectoryAuthResult.Fail("This account is disabled.");

            var info = ToUserInfo(principal);
            var roles = ResolveGroupRoles(principal);

            return DirectoryAuthResult.Success(info.Username, info, roles);
        }, ct);

    public Task<DirectoryUserInfo?> FindUserAsync(string username, CancellationToken ct = default)
        => Task.Run<DirectoryUserInfo?>(() =>
        {
            var samAccountName = Normalize.Username(username);
            using var ctx = CreateContext();
            using var principal = UserPrincipal.FindByIdentity(ctx, IdentityType.SamAccountName, samAccountName);
            return principal is null ? null : ToUserInfo(principal);
        }, ct);

    public Task<IReadOnlyList<DirectoryUserInfo>> SearchUsersAsync(string query, int maxResults = 20, CancellationToken ct = default)
        => Task.Run<IReadOnlyList<DirectoryUserInfo>>(() =>
        {
            var term = (query ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(term))
                return Array.Empty<DirectoryUserInfo>();

            var escaped = EscapeLdapFilter(term);
            var path = string.IsNullOrWhiteSpace(_ad.Container)
                ? _ad.LdapPath
                : $"LDAP://{_ad.Domain}/{_ad.Container}";

            using var root = new DirectoryEntry(path, _ad.ServiceAccountUsername, _ad.ServiceAccountPassword);
            using var searcher = new DirectorySearcher(root)
            {
                Filter = $"(&(objectCategory=person)(objectClass=user)(!(userAccountControl:1.2.840.113556.1.4.803:=2))(|(sAMAccountName={escaped}*)(displayName={escaped}*)(cn={escaped}*)))",
                SizeLimit = maxResults
            };

            searcher.PropertiesToLoad.Add("sAMAccountName");
            searcher.PropertiesToLoad.Add("displayName");
            searcher.PropertiesToLoad.Add("department");
            searcher.PropertiesToLoad.Add("title");
            searcher.PropertiesToLoad.Add("mail");
            searcher.PropertiesToLoad.Add("description");

            using var results = searcher.FindAll();
            var list = new List<DirectoryUserInfo>(results.Count);

            foreach (SearchResult sr in results)
            {
                var sam = GetProp(sr, "sAMAccountName");
                if (string.IsNullOrWhiteSpace(sam)) continue;

                list.Add(new DirectoryUserInfo(
                    Username: Normalize.Username(sam),
                    DisplayName: GetProp(sr, "displayName"),
                    Department: GetProp(sr, "department"),
                    Title: GetProp(sr, "title"),
                    Email: GetProp(sr, "mail"),
                    IsActive: true,
                    EmployeeId: GetProp(sr, "description")));
            }

            return list
                .OrderBy(u => u.DisplayName ?? u.Username, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct);

    private static string? GetProp(SearchResult sr, string name) =>
        sr.Properties.Contains(name) && sr.Properties[name].Count > 0
            ? sr.Properties[name][0]?.ToString()?.Trim()
            : null;

    private static string EscapeLdapFilter(string value) =>
        value
            .Replace("\\", "\\5c")
            .Replace("*", "\\2a")
            .Replace("(", "\\28")
            .Replace(")", "\\29")
            .Replace("\0", "\\00");

    public Task<IReadOnlyList<string>> GetGroupRolesAsync(string username, CancellationToken ct = default)
        => Task.Run<IReadOnlyList<string>>(() =>
        {
            var samAccountName = Normalize.Username(username);
            using var ctx = CreateContext();
            using var principal = UserPrincipal.FindByIdentity(ctx, IdentityType.SamAccountName, samAccountName);
            return principal is null ? Array.Empty<string>() : ResolveGroupRoles(principal);
        }, ct);

    public Task<int> CountEnabledUsersAsync(CancellationToken ct = default)
        => Task.Run(() =>
        {
            try
            {
                // Scope to the Container OU when configured, else the whole domain.
                var path = string.IsNullOrWhiteSpace(_ad.Container)
                    ? _ad.LdapPath
                    : $"LDAP://{_ad.Domain}/{_ad.Container}";

                using var root = new DirectoryEntry(path, _ad.ServiceAccountUsername, _ad.ServiceAccountPassword);

                // Enabled person accounts only:
                //   objectCategory=person + objectClass=user  -> real users, not computers/groups
                //   !(userAccountControl & 2)                 -> excludes disabled accounts
                using var searcher = new DirectorySearcher(root)
                {
                    Filter = "(&(objectCategory=person)(objectClass=user)(!(userAccountControl:1.2.840.113556.1.4.803:=2)))",
                    PageSize = 1000
                };
                searcher.PropertiesToLoad.Add("sAMAccountName");

                using var results = searcher.FindAll();
                return results.Count;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not count enabled AD users for domain {Domain}.", _ad.Domain);
                return -1;
            }
        }, ct);

    public Task<bool> TestConnectionAsync(CancellationToken ct = default)
        => Task.Run(() =>
        {
            try
            {
                using var ctx = CreateContext();

                // ConnectedServer forces the lazy bind to actually happen; merely
                // constructing a PrincipalContext contacts nothing.
                var server = ctx.ConnectedServer;
                logger.LogInformation("AD test-bind succeeded against {Server} for domain {Domain}", server, _ad.Domain);

                // Both role groups must exist, or every login silently yields no roles.
                foreach (var groupName in new[] { _ad.AdminGroup, _ad.HrGroup })
                {
                    using var group = GroupPrincipal.FindByIdentity(ctx, groupName);
                    if (group is null)
                    {
                        logger.LogError("Configured group '{Group}' was not found in domain {Domain}.", groupName, _ad.Domain);
                        return false;
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "AD test-bind failed for domain {Domain}", _ad.Domain);
                return false;
            }
        }, ct);

    private IReadOnlyList<string> ResolveGroupRoles(UserPrincipal principal)
    {
        var roles = new List<string>();

        // GetAuthorizationGroups expands nesting, so a user in a group that is
        // itself a member of the Admin group still resolves correctly.
        HashSet<string> groups;
        try
        {
            groups = principal.GetAuthorizationGroups()
                .Select(g => g.SamAccountName ?? g.Name)
                .Where(n => !string.IsNullOrEmpty(n))
                .ToHashSet(StringComparer.OrdinalIgnoreCase)!;
        }
        catch (Exception ex)
        {
            // A single unresolvable foreign-security-principal can blow up the
            // whole enumeration; fall back to direct membership rather than
            // denying the login outright.
            logger.LogWarning(ex, "GetAuthorizationGroups failed for {User}; falling back to direct group membership.", principal.SamAccountName);
            groups = principal.GetGroups()
                .Select(g => g.SamAccountName ?? g.Name)
                .Where(n => !string.IsNullOrEmpty(n))
                .ToHashSet(StringComparer.OrdinalIgnoreCase)!;
        }

        if (!string.IsNullOrWhiteSpace(_ad.AdminGroup) && groups.Contains(_ad.AdminGroup))
            roles.Add(RoleNames.Admin);

        if (!string.IsNullOrWhiteSpace(_ad.HrGroup) && groups.Contains(_ad.HrGroup))
            roles.Add(RoleNames.HR);

        return roles;
    }

    private static DirectoryUserInfo ToUserInfo(UserPrincipal principal)
    {
        string? department = null;
        string? title = null;
        string? employeeId = null;

        // department, title and description are not surfaced on UserPrincipal;
        // read them off the underlying DirectoryEntry. The organisation stores
        // the Employee ID in the AD "description" attribute.
        if (principal.GetUnderlyingObject() is DirectoryEntry entry)
        {
            department = entry.Properties["department"]?.Value?.ToString();
            title = entry.Properties["title"]?.Value?.ToString();
            employeeId = entry.Properties["description"]?.Value?.ToString();
        }

        return new DirectoryUserInfo(
            Username: Normalize.Username(principal.SamAccountName ?? principal.Name ?? string.Empty),
            DisplayName: principal.DisplayName ?? principal.Name,
            Department: department,
            Title: title,
            Email: principal.EmailAddress,
            IsActive: principal.Enabled ?? true,
            EmployeeId: employeeId);
    }
}
