using System.ServiceProcess;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace Attendance.WindowsAgent;

public record SessionChange(int SessionId, SessionChangeReason Reason, DateTimeOffset At);

/// <summary>Hand-off between the service control handler and the worker.</summary>
public class SessionChangeQueue
{
    private readonly Channel<SessionChange> _channel = Channel.CreateUnbounded<SessionChange>(
        new UnboundedChannelOptions { SingleReader = true });

    public ChannelWriter<SessionChange> Writer => _channel.Writer;
    public ChannelReader<SessionChange> Reader => _channel.Reader;
}

/// <summary>
/// Windows service lifetime that opts in to session-change notifications.
///
/// Why not SystemEvents.SessionSwitch: that API is driven by a hidden window
/// pumping WM_WTSSESSION_CHANGE for the process's own interactive session. A
/// service runs in session 0 with no interactive desktop, so it never receives
/// those messages — the agent would run happily and report nothing at all.
///
/// SERVICE_CONTROL_SESSIONCHANGE is the mechanism the SCM provides to services
/// for exactly this purpose. Setting CanHandleSessionChangeEvent tells the SCM
/// to deliver it, and OnSessionChange then fires for every logon, logoff, lock
/// and unlock on any session on the machine, whether or not anyone is signed in
/// when the service starts.
/// </summary>
public class SessionAwareServiceLifetime : WindowsServiceLifetime
{
    private readonly SessionChangeQueue _queue;
    private readonly ILogger<SessionAwareServiceLifetime> _logger;

    public SessionAwareServiceLifetime(
        IHostEnvironment environment,
        IHostApplicationLifetime applicationLifetime,
        ILoggerFactory loggerFactory,
        IOptions<HostOptions> optionsAccessor,
        SessionChangeQueue queue)
        : base(environment, applicationLifetime, loggerFactory, optionsAccessor)
    {
        _queue = queue;
        _logger = loggerFactory.CreateLogger<SessionAwareServiceLifetime>();

        // Without this the SCM never sends SERVICE_CONTROL_SESSIONCHANGE and
        // OnSessionChange below is dead code.
        CanHandleSessionChangeEvent = true;
        CanShutdown = true;
    }

    protected override void OnSessionChange(SessionChangeDescription changeDescription)
    {
        base.OnSessionChange(changeDescription);

        // Stamp the time here, in the control handler, rather than when the
        // worker gets round to it: a busy or blocked worker must not skew the
        // recorded moment of a logon.
        var change = new SessionChange(changeDescription.SessionId, changeDescription.Reason, DateTimeOffset.UtcNow);

        _logger.LogInformation("Session change: {Reason} on session {SessionId}.",
            changeDescription.Reason, changeDescription.SessionId);

        // The control handler must return promptly or the SCM considers the
        // service hung, so this only ever enqueues. All I/O happens on the worker.
        if (!_queue.Writer.TryWrite(change))
            _logger.LogError("Could not enqueue session change {Reason} for session {SessionId}.",
                changeDescription.Reason, changeDescription.SessionId);
    }
}
