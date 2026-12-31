using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Attendance.WindowsAgent;

public class QueuedEvent
{
    [JsonPropertyName("username")] public string Username { get; set; } = string.Empty;
    [JsonPropertyName("eventType")] public string EventType { get; set; } = string.Empty;
    [JsonPropertyName("timestamp")] public DateTimeOffset Timestamp { get; set; }
    [JsonPropertyName("machineName")] public string MachineName { get; set; } = string.Empty;
    [JsonPropertyName("os")] public string OS { get; set; } = "windows";
    [JsonPropertyName("clientEventId")] public string ClientEventId { get; set; } = string.Empty;
}

/// <summary>
/// Durable local queue, stored as JSON Lines.
///
/// Append-only writes with FileShare.Read mean a crash mid-write can at worst
/// leave one truncated trailing line, which is skipped on read rather than
/// poisoning the file. A flat file is used over SQLite because the access
/// pattern is strictly append-then-truncate-prefix, which needs no engine, and
/// because one fewer native dependency keeps the self-contained MSI simple.
///
/// Every method is guarded by a lock: the session-change path and the flush
/// timer both touch the file.
/// </summary>
public class EventQueue
{
    private readonly string _path;
    private readonly int _maxEvents;
    private readonly ILogger<EventQueue> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public EventQueue(IOptions<AgentOptions> options, ILogger<EventQueue> logger)
    {
        var dir = options.Value.ResolveDataDirectory();
        Directory.CreateDirectory(dir);

        _path = System.IO.Path.Combine(dir, "queue.jsonl");
        _maxEvents = options.Value.MaxQueuedEvents;
        _logger = logger;
    }

    /// <summary>Named FilePath, not Path, so it does not shadow System.IO.Path inside this class.</summary>
    public string FilePath => _path;

    public async Task EnqueueAsync(QueuedEvent e, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var line = JsonSerializer.Serialize(e, Json);

            // Append and flush to disk before returning. An event acknowledged
            // in memory but lost to a power cut is exactly the data loss the
            // queue exists to prevent.
            await using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            await writer.WriteLineAsync(line);
            await writer.FlushAsync(ct);

            _logger.LogInformation("Queued {EventType} for {User} at {Time:o}.", e.EventType, e.Username, e.Timestamp);
        }
        finally
        {
            _lock.Release();
        }

        await TrimIfOversizedAsync(ct);
    }

    /// <summary>Oldest-first, capped at <paramref name="max"/>.</summary>
    public async Task<List<QueuedEvent>> PeekAsync(int max, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            return ReadAll().Take(max).ToList();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Drops the first <paramref name="count"/> events after a successful send.
    /// Only ever called with a count the server confirmed, so an event is never
    /// removed before it is safely stored centrally.
    /// </summary>
    public async Task DequeueAsync(int count, CancellationToken ct = default)
    {
        if (count <= 0) return;

        await _lock.WaitAsync(ct);
        try
        {
            var remaining = ReadAll().Skip(count).ToList();
            await RewriteAsync(remaining, ct);

            _logger.LogInformation("Removed {Count} sent events; {Remaining} still queued.", count, remaining.Count);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<int> CountAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            return ReadAll().Count();
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task TrimIfOversizedAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var all = ReadAll().ToList();
            if (all.Count <= _maxEvents) return;

            var drop = all.Count - _maxEvents;
            var kept = all.Skip(drop).ToList();

            // Loud: this is real attendance data being discarded, and the only
            // trace will be this line in the event log.
            _logger.LogError(
                "Local queue exceeded {Max} events; discarding the {Drop} oldest. " +
                "This machine has been unable to reach the server for a long time and attendance data has been LOST.",
                _maxEvents, drop);

            await RewriteAsync(kept, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    private IEnumerable<QueuedEvent> ReadAll()
    {
        if (!File.Exists(_path)) yield break;

        foreach (var line in File.ReadLines(_path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            QueuedEvent? parsed = null;
            try
            {
                parsed = JsonSerializer.Deserialize<QueuedEvent>(line, Json);
            }
            catch (JsonException)
            {
                // A torn final line from an interrupted write. Skipping it loses
                // one event; refusing to parse the file would lose all of them.
                _logger.LogWarning("Skipping an unreadable line in the queue file.");
            }

            if (parsed is not null) yield return parsed;
        }
    }

    private async Task RewriteAsync(List<QueuedEvent> events, CancellationToken ct)
    {
        // Write-then-replace: a crash during rewrite leaves the original file
        // intact rather than a half-written queue.
        var temp = _path + ".tmp";

        await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
        {
            foreach (var e in events)
                await writer.WriteLineAsync(JsonSerializer.Serialize(e, Json));

            await writer.FlushAsync(ct);
        }

        File.Move(temp, _path, overwrite: true);
    }
}
