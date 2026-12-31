using System.Collections.Concurrent;
using System.ServiceProcess;

namespace Attendance.WindowsAgent;

/// <summary>
/// Turns session-change notifications into queued events, and drains the queue
/// whenever the server is reachable.
/// </summary>
public class AgentWorker(
    SessionChangeQueue sessionChanges,
    EventQueue queue,
    AttendanceApiClient api,
    IOptions<AgentOptions> options,
    ILogger<AgentWorker> logger) : BackgroundService
{
    private readonly AgentOptions _opt = options.Value;

    /// <summary>
    /// Session id -> the user last seen on it. Populated whenever the session is
    /// alive (logon, unlock, or the startup scan).
    ///
    /// This exists because on a logoff or RDP disconnect the session is usually
    /// already torn down by the time the notification is handled, so
    /// WTSQuerySessionInformation returns nothing and the user cannot be
    /// resolved live. Without a cached identity the logoff -- the event that
    /// *closes* someone's attendance for the day -- gets dropped. Confirmed
    /// against a real RDP sign-out during testing.
    /// </summary>
    private readonly ConcurrentDictionary<int, SessionUser> _sessionUsers = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Attendance agent {Version} starting on {Machine}; server {Url}.",
            AgentVersion.Current, Environment.MachineName, _opt.ApiBaseUrl);

        await api.EnsureEnrolledAsync(stoppingToken);

        if (_opt.ReportExistingSessionsOnStartup)
            await ReportExistingSessionsAsync(stoppingToken);

        // Two independent loops: one reacts to session changes as they arrive,
        // the other retries the backlog on a timer. Keeping them apart means a
        // server outage never delays recording a logon locally.
        var consume = ConsumeSessionChangesAsync(stoppingToken);
        var flush = FlushLoopAsync(stoppingToken);

        await Task.WhenAll(consume, flush);
    }

    private async Task ConsumeSessionChangesAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var change in sessionChanges.Reader.ReadAllAsync(ct))
            {
                try
                {
                    await HandleSessionChangeAsync(change, ct);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to handle session change {Reason} on session {Session}.",
                        change.Reason, change.SessionId);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Service stopping.
        }
    }

    private async Task HandleSessionChangeAsync(SessionChange change, CancellationToken ct)
    {
        var eventType = MapEventType(change.Reason);
        if (eventType is null)
        {
            logger.LogDebug("Ignoring session change {Reason}; not an attendance event.", change.Reason);
            return;
        }

        // Resolve live when the session is alive (logon, unlock, lock), and
        // refresh the cache. On logoff/disconnect the live query usually fails
        // because the session is already gone -- fall back to the identity we
        // cached while it was alive, so the closing event is not lost.
        var user = WtsSessionResolver.Resolve(change.SessionId);
        if (user is not null)
        {
            _sessionUsers[change.SessionId] = user;
        }
        else if (_sessionUsers.TryGetValue(change.SessionId, out var cached))
        {
            user = cached;
            logger.LogInformation(
                "Session {Session} was already gone on {Reason}; using the cached user {User}.",
                change.SessionId, change.Reason, user.QualifiedName);
        }

        if (user is null)
        {
            // Genuinely never seen this session alive (e.g. an RDP connect that
            // resolves a moment later on the following logon). Dropping it is
            // safe because the paired logon/logoff still carries the identity.
            logger.LogWarning(
                "Could not resolve a user for session {Session} on {Reason} (session gone and not seen before). Event not recorded.",
                change.SessionId, change.Reason);
            return;
        }

        await queue.EnqueueAsync(new QueuedEvent
        {
            Username = user.QualifiedName,
            EventType = eventType,
            Timestamp = change.At,
            MachineName = Environment.MachineName,
            OS = "windows",

            // Idempotency key: lets the agent re-send after an ambiguous failure
            // without the server double-counting.
            ClientEventId = Guid.NewGuid().ToString("n")
        }, ct);

        // The session has ended; stop tracking it once the logoff is safely queued.
        if (eventType == "logoff")
            _sessionUsers.TryRemove(change.SessionId, out _);

        // Send immediately; if the server is down the flush loop keeps trying.
        await FlushAsync(ct);
    }

    /// <summary>
    /// Catches users already signed in when the service starts — an agent
    /// installed at 2pm would otherwise record nothing for someone who logged on
    /// at 9am. The recorded time is "now", not the real logon, which understates
    /// rather than invents attendance.
    /// </summary>
    private async Task ReportExistingSessionsAsync(CancellationToken ct)
    {
        try
        {
            var sessions = WtsSessionResolver.EnumerateActiveSessions();

            foreach (var user in sessions)
            {
                // Cache now, so a later logoff on this session resolves from the
                // cache even though the session will be gone by then.
                _sessionUsers[user.SessionId] = user;

                logger.LogInformation("Session {Id} already active for {User} at startup; recording a logon.",
                    user.SessionId, user.QualifiedName);

                await queue.EnqueueAsync(new QueuedEvent
                {
                    Username = user.QualifiedName,
                    EventType = "logon",
                    Timestamp = DateTimeOffset.UtcNow,
                    MachineName = Environment.MachineName,
                    OS = "windows",
                    ClientEventId = Guid.NewGuid().ToString("n")
                }, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not enumerate active sessions at startup.");
        }
    }

    private async Task FlushLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_opt.RetryIntervalSeconds));
        var lastHeartbeat = DateTimeOffset.MinValue;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await FlushAsync(ct);

                if (DateTimeOffset.UtcNow - lastHeartbeat > TimeSpan.FromMinutes(_opt.HeartbeatMinutes))
                {
                    if (await api.PingAsync(ct))
                        lastHeartbeat = DateTimeOffset.UtcNow;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The loop must survive anything: it is the only thing that will
                // ever deliver the backlog.
                logger.LogError(ex, "Flush loop iteration failed; continuing.");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(ct)) return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task FlushAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var batch = await queue.PeekAsync(_opt.BatchSize, ct);
            if (batch.Count == 0) return;

            var outcome = await api.SendAsync(batch, ct);

            switch (outcome)
            {
                case SendOutcome.Delivered:
                    await queue.DequeueAsync(batch.Count, ct);
                    // Loop again: a long backlog drains in batches.
                    continue;

                case SendOutcome.PermanentlyRejected:
                    // Drop them. They are unacceptable to the server, and leaving
                    // them at the head of the queue would block every later event.
                    logger.LogError("Dropping {Count} events the server will never accept.", batch.Count);
                    await queue.DequeueAsync(batch.Count, ct);
                    continue;

                case SendOutcome.Unauthorized:
                    if (!await api.EnsureEnrolledAsync(ct))
                    {
                        logger.LogWarning("Re-enrolment failed; {Count} events stay queued.", batch.Count);
                        return;
                    }
                    continue;

                case SendOutcome.Retry:
                default:
                    return;
            }
        }
    }

    /// <summary>
    /// Maps Windows session reasons onto the four event types the server knows.
    /// RDP connect/disconnect are treated as unlock/lock: for a remote worker
    /// those are exactly the moments they start and stop being present.
    /// </summary>
    private static string? MapEventType(SessionChangeReason reason) => reason switch
    {
        SessionChangeReason.SessionLogon => "logon",
        SessionChangeReason.SessionLogoff => "logoff",
        SessionChangeReason.SessionLock => "lock",
        SessionChangeReason.SessionUnlock => "unlock",

        SessionChangeReason.RemoteConnect => "unlock",
        SessionChangeReason.RemoteDisconnect => "lock",
        SessionChangeReason.ConsoleConnect => "unlock",
        SessionChangeReason.ConsoleDisconnect => "lock",

        // SessionRemoteControl (shadowing) says nothing about the user's presence.
        _ => null
    };
}
