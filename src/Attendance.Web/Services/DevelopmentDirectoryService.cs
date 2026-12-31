using Attendance.Data.Entities;

namespace Attendance.Web.Services;

/// <summary>
/// In-memory stub so the app can be run and demoed without a domain controller.
/// Program.cs refuses to register this outside the Development environment, and
/// it is never reachable in an IIS deployment where ASPNETCORE_ENVIRONMENT is
/// Production. Password for every stub account is "dev".
/// </summary>
public class DevelopmentDirectoryService(ILogger<DevelopmentDirectoryService> logger) : IDirectoryService
{
    private const string DevPassword = "dev";

    private static readonly Dictionary<string, (DirectoryUserInfo User, string[] Roles)> Accounts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["admin"] = (new DirectoryUserInfo("admin", "Dev Admin", "IT", "Administrator", "admin@dev.local", true),
                         [RoleNames.Admin, RoleNames.HR]),
            ["hr"] = (new DirectoryUserInfo("hr", "Dev HR User", "Human Resources", "HR Officer", "hr@dev.local", true),
                      [RoleNames.HR]),
            ["jdoe"] = (new DirectoryUserInfo("jdoe", "Jane Doe", "Engineering", "Developer", "jdoe@dev.local", true),
                        []),
            ["asmith"] = (new DirectoryUserInfo("asmith", "Alan Smith", "Engineering", "Developer", "asmith@dev.local", true),
                          []),
            ["bwong"] = (new DirectoryUserInfo("bwong", "Bea Wong", "Finance", "Analyst", "bwong@dev.local", true),
                         []),
        };

    public Task<DirectoryAuthResult> AuthenticateAsync(string username, string password, CancellationToken ct = default)
    {
        var name = Normalize.Username(username);
        logger.LogWarning("DEVELOPMENT directory in use — no real AD validation is happening.");

        if (!Accounts.TryGetValue(name, out var account) || password != DevPassword)
            return Task.FromResult(DirectoryAuthResult.Fail("Invalid username or password."));

        return Task.FromResult(DirectoryAuthResult.Success(name, account.User, account.Roles));
    }

    public Task<DirectoryUserInfo?> FindUserAsync(string username, CancellationToken ct = default)
    {
        // Default struct on a miss leaves User null, which is the "not found" contract.
        Accounts.TryGetValue(Normalize.Username(username), out var account);
        return Task.FromResult<DirectoryUserInfo?>(account.User);
    }

    public Task<IReadOnlyList<DirectoryUserInfo>> SearchUsersAsync(string query, int maxResults = 20, CancellationToken ct = default)
    {
        var term = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(term))
            return Task.FromResult<IReadOnlyList<DirectoryUserInfo>>([]);

        var matches = Accounts.Values
            .Select(a => a.User)
            .Where(u => u.Username.StartsWith(term, StringComparison.OrdinalIgnoreCase)
                     || (!string.IsNullOrEmpty(u.DisplayName) && u.DisplayName.StartsWith(term, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(u => u.DisplayName ?? u.Username, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();

        return Task.FromResult<IReadOnlyList<DirectoryUserInfo>>(matches);
    }

    public Task<IReadOnlyList<string>> GetGroupRolesAsync(string username, CancellationToken ct = default)
    {
        Accounts.TryGetValue(Normalize.Username(username), out var account);
        return Task.FromResult<IReadOnlyList<string>>(account.Roles ?? []);
    }

    public Task<int> CountEnabledUsersAsync(CancellationToken ct = default) => Task.FromResult(Accounts.Count);

    public Task<bool> TestConnectionAsync(CancellationToken ct = default) => Task.FromResult(true);
}
