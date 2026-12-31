namespace Attendance.Web.Services;

/// <summary>Directory attributes for a single AD user.</summary>
public record DirectoryUserInfo(
    string Username,
    string? DisplayName,
    string? Department,
    string? Title,
    string? Email,
    bool IsActive,
    string? EmployeeId = null);

public record DirectoryAuthResult(
    bool Succeeded,
    string? Username,
    DirectoryUserInfo? User,
    IReadOnlyList<string> Roles,
    string? FailureReason)
{
    public static DirectoryAuthResult Fail(string reason) =>
        new(false, null, null, Array.Empty<string>(), reason);

    public static DirectoryAuthResult Success(string username, DirectoryUserInfo user, IReadOnlyList<string> roles) =>
        new(true, username, user, roles, null);
}

public interface IDirectoryService
{
    /// <summary>
    /// Validates credentials against AD and resolves roles from group membership.
    /// Returns a failure result for bad credentials; throws
    /// <see cref="DirectoryUnavailableException"/> if the directory cannot be reached
    /// (callers must distinguish "wrong password" from "AD is down").
    /// </summary>
    Task<DirectoryAuthResult> AuthenticateAsync(string username, string password, CancellationToken ct = default);

    /// <summary>Looks up a user without authenticating. Returns null if not found.</summary>
    Task<DirectoryUserInfo?> FindUserAsync(string username, CancellationToken ct = default);

    /// <summary>Searches enabled AD users whose username or display name starts with <paramref name="query"/>.</summary>
    Task<IReadOnlyList<DirectoryUserInfo>> SearchUsersAsync(string query, int maxResults = 20, CancellationToken ct = default);

    /// <summary>Roles implied by AD group membership alone, before app-level overrides.</summary>
    Task<IReadOnlyList<string>> GetGroupRolesAsync(string username, CancellationToken ct = default);

    /// <summary>
    /// Count of enabled user accounts in the directory (the employee headcount
    /// shown on the report). Returns -1 if the directory could not be queried.
    /// </summary>
    Task<int> CountEnabledUsersAsync(CancellationToken ct = default);

    /// <summary>Test-bind used by the startup check and the health endpoint.</summary>
    Task<bool> TestConnectionAsync(CancellationToken ct = default);
}

/// <summary>Raised when the directory itself is unreachable, as opposed to a rejected credential.</summary>
public class DirectoryUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);
