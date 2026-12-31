using System.ComponentModel.DataAnnotations;

namespace Attendance.Web.Options;

public enum DirectoryMode
{
    /// <summary>Bind against a real domain controller. The only supported production value.</summary>
    ActiveDirectory = 0,

    /// <summary>
    /// In-memory stub directory for local development. Refused at startup unless
    /// the host environment is Development.
    /// </summary>
    Development = 1
}

/// <summary>
/// Every value here is deployment-specific and must come from appsettings.json.
/// No organisation's domain, OU or group name appears anywhere in source.
/// </summary>
public class ActiveDirectoryOptions
{
    public const string SectionName = "ActiveDirectory";

    public DirectoryMode Mode { get; set; } = DirectoryMode.ActiveDirectory;

    /// <summary>Fully-qualified domain name, e.g. "corp.example.com".</summary>
    [Required(AllowEmptyStrings = false)]
    public string Domain { get; set; } = string.Empty;

    /// <summary>
    /// Full LDAP path used for the bind, e.g.
    /// "LDAP://corp.example.com/DC=corp,DC=example,DC=com".
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    public string LdapPath { get; set; } = string.Empty;

    /// <summary>
    /// Read-only service account used to look up users and groups, in
    /// DOMAIN\\user or user@domain form. Needs no privileges beyond directory read.
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    public string ServiceAccountUsername { get; set; } = string.Empty;

    /// <summary>
    /// Supply via user-secrets, environment variable
    /// (ActiveDirectory__ServiceAccountPassword) or a protected appsettings file.
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    public string ServiceAccountPassword { get; set; } = string.Empty;

    /// <summary>AD group whose members receive the Admin role.</summary>
    [Required(AllowEmptyStrings = false)]
    public string AdminGroup { get; set; } = string.Empty;

    /// <summary>AD group whose members receive the HR role.</summary>
    [Required(AllowEmptyStrings = false)]
    public string HrGroup { get; set; } = string.Empty;

    /// <summary>
    /// Optional OU distinguished name to scope searches, e.g.
    /// "OU=Staff,DC=corp,DC=example,DC=com". Null searches the whole domain.
    /// </summary>
    public string? Container { get; set; }

    /// <summary>Abort a bind that hangs rather than tying up a request thread.</summary>
    [Range(1, 120)]
    public int ConnectTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// When true, a failed startup test-bind stops the host instead of merely
    /// logging. Keep true in production: a silently AD-less deployment locks
    /// every user out with no obvious cause.
    /// </summary>
    public bool FailStartupIfUnreachable { get; set; } = true;
}
