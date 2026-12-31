using System.ComponentModel.DataAnnotations;

namespace Attendance.WindowsAgent;

/// <summary>
/// Read from agent.config.json next to the executable. The MSI writes this file
/// at install time from its properties, so nothing here is compiled in.
/// </summary>
public class AgentOptions
{
    public const string SectionName = "Agent";

    /// <summary>Base URL of the central web app, e.g. "https://attendance.corp.example.com".</summary>
    [Required(AllowEmptyStrings = false)]
    public string ApiBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Shared install key used once to self-enrol. After enrolment the agent
    /// uses its own per-machine key and this value is no longer consulted.
    /// </summary>
    public string? InstallKey { get; set; }

    /// <summary>
    /// Optional pre-issued per-machine key. Set this to skip enrolment entirely
    /// (for a machine provisioned by hand from the admin panel).
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>How often the queue is flushed when there is anything to send.</summary>
    [Range(5, 3600)]
    public int RetryIntervalSeconds { get; set; } = 60;

    /// <summary>Heartbeat so a healthy but idle machine still reports "last seen".</summary>
    [Range(1, 1440)]
    public int HeartbeatMinutes { get; set; } = 15;

    /// <summary>Events per POST when flushing a backlog.</summary>
    [Range(1, 500)]
    public int BatchSize { get; set; } = 100;

    /// <summary>
    /// Bound on the local queue. A machine offline for months must not fill its
    /// own disk; past this, the oldest events are dropped and the loss is logged.
    /// </summary>
    [Range(100, 1_000_000)]
    public int MaxQueuedEvents { get; set; } = 50_000;

    [Range(5, 300)]
    public int HttpTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Directory for the queue and the issued key. Defaults to
    /// %ProgramData%\AttendanceAgent, which survives an MSI upgrade.
    /// </summary>
    public string? DataDirectory { get; set; }

    /// <summary>
    /// Emit a synthetic logon for sessions already active when the service
    /// starts. Without it, installing or updating the agent mid-shift loses the
    /// user's day entirely. The aggregator keeps the earliest start per session,
    /// so a duplicate from a service restart is harmless.
    /// </summary>
    public bool ReportExistingSessionsOnStartup { get; set; } = true;

    public string ResolveDataDirectory() =>
        string.IsNullOrWhiteSpace(DataDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AttendanceAgent")
            : DataDirectory;
}
