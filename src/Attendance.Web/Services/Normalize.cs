namespace Attendance.Web.Services;

/// <summary>
/// One canonical username form across agents, AD and the database.
/// Agents report variously as "CORP\jdoe", "jdoe@corp.example.com" or "jdoe";
/// all three must roll up to the same person.
/// </summary>
public static class Normalize
{
    public static string Username(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        var value = raw.Trim();

        // DOMAIN\user -> user
        var slash = value.LastIndexOf('\\');
        if (slash >= 0 && slash < value.Length - 1)
            value = value[(slash + 1)..];

        // user@domain.com -> user
        var at = value.IndexOf('@');
        if (at > 0)
            value = value[..at];

        return value.Trim().ToLowerInvariant();
    }

    public static string MachineName(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().ToLowerInvariant();

    public static string OperatingSystem(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().ToLowerInvariant();

    public static string EventType(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().ToLowerInvariant();
}
