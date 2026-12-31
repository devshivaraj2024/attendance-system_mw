using System.Collections.Concurrent;
using System.Threading.Channels;
using Attendance.Data;
using Attendance.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Web.Services;

/// <summary>
/// Keeps the DirectoryUsers cache warm so reports can filter by department
/// without an LDAP round-trip per row.
///
/// Ingestion calls <see cref="QueueRefresh"/> and returns immediately; the
/// lookup happens on a background worker. An agent posting an event must never
/// block on, or fail because of, a slow domain controller.
/// </summary>
public class DirectoryUserSync(ILogger<DirectoryUserSync> logger)
{
    /// <summary>Bounded so a directory outage cannot grow the queue without limit.</summary>
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(
        new BoundedChannelOptions(5000)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true
        });

    /// <summary>Suppresses repeat lookups for a user already refreshed recently.</summary>
    private readonly ConcurrentDictionary<string, DateTime> _recentlyQueued = new(StringComparer.OrdinalIgnoreCase);

    public static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(12);

    public ChannelReader<string> Reader => _queue.Reader;

    public void QueueRefresh(string username)
    {
        var name = Normalize.Username(username);
        if (string.IsNullOrEmpty(name)) return;

        var now = DateTime.UtcNow;

        if (_recentlyQueued.TryGetValue(name, out var last) && now - last < RefreshInterval)
            return;

        _recentlyQueued[name] = now;

        if (!_queue.Writer.TryWrite(name))
            logger.LogWarning("Directory sync queue is full; skipping refresh for {User}.", name);
    }
}

/// <summary>Drains the sync queue and upserts DirectoryUsers rows.</summary>
public class DirectoryUserSyncService(
    DirectoryUserSync sync,
    IServiceScopeFactory scopeFactory,
    ILogger<DirectoryUserSyncService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var username in sync.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await RefreshAsync(username, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // A directory hiccup must not tear down the worker; the user is
                // simply re-queued the next time they generate an event.
                logger.LogWarning(ex, "Directory refresh failed for {User}.", username);
            }
        }
    }

    private async Task RefreshAsync(string username, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
        var directory = scope.ServiceProvider.GetRequiredService<IDirectoryService>();

        var existing = await db.DirectoryUsers.FirstOrDefaultAsync(u => u.Username == username, ct);

        if (existing is not null && DateTime.UtcNow - existing.LastSyncedUtc < DirectoryUserSync.RefreshInterval)
            return;

        var info = await directory.FindUserAsync(username, ct);

        if (existing is null)
        {
            // Insert a row even when AD has no such user, so reports can still
            // show the raw username rather than dropping the events entirely.
            existing = new DirectoryUser { Username = username };
            db.DirectoryUsers.Add(existing);
        }

        if (info is not null)
        {
            existing.DisplayName = info.DisplayName;
            existing.EmployeeId = info.EmployeeId;
            existing.Department = info.Department;
            existing.Title = info.Title;
            existing.Email = info.Email;
            existing.IsActive = info.IsActive;
        }
        else
        {
            existing.IsActive = false;
            logger.LogInformation("User {User} reported an event but was not found in AD; marked inactive.", username);
        }

        existing.LastSyncedUtc = DateTime.UtcNow;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
        {
            // Two events for a brand-new user raced to insert the same row.
            // Harmless: the other request wrote the same data.
            logger.LogDebug("Concurrent insert for directory user {User}; ignoring.", username);
        }
    }
}
