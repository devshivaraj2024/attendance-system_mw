using System.Security.Claims;
using Attendance.Data;
using Attendance.Data.Entities;
using Attendance.Web.Models;
using Attendance.Web.Options;
using Attendance.Web.Security;
using Attendance.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Attendance.Web.Controllers.Api;

[ApiController]
[Route("api/attendance")]
[Authorize(AuthenticationSchemes = AgentApiKeyOptions.SchemeName)]
// See AgentsApiController: key-authenticated, cookie-free, so the global
// antiforgery filter must not apply.
[IgnoreAntiforgeryToken]
public class AttendanceApiController(
    AttendanceDbContext db,
    IOptions<AgentOptions> agentOptions,
    DirectoryUserSync directorySync,
    TimeProvider clock,
    ILogger<AttendanceApiController> logger) : ControllerBase
{
    private readonly AgentOptions _opt = agentOptions.Value;

    /// <summary>Single-event ingestion. The primary contract both agents use.</summary>
    [HttpPost("event")]
    [ProducesResponseType(typeof(IngestResultDto), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> PostEvent([FromBody] AttendanceEventDto dto, CancellationToken ct)
    {
        var result = await IngestAsync([dto], ct);

        if (result.Accepted == 0 && result.Duplicates == 0)
            return BadRequest(result);

        return Accepted(result);
    }

    /// <summary>
    /// Batch ingestion. An agent coming back from an outage flushes its whole
    /// queue here rather than paying a round-trip per event.
    /// </summary>
    [HttpPost("events")]
    [ProducesResponseType(typeof(IngestResultDto), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> PostEvents([FromBody] AttendanceEventBatchDto batch, CancellationToken ct)
    {
        if (batch.Events.Count == 0)
            return BadRequest(new IngestResultDto { Errors = { "Batch contained no events." } });

        if (batch.Events.Count > _opt.MaxBatchSize)
            return BadRequest(new IngestResultDto { Errors = { $"Batch of {batch.Events.Count} exceeds the limit of {_opt.MaxBatchSize}." } });

        return Accepted(await IngestAsync(batch.Events, ct));
    }

    /// <summary>Cheap liveness probe agents call to confirm key + connectivity before flushing a queue.</summary>
    [HttpGet("ping")]
    public async Task<IActionResult> Ping(CancellationToken ct)
    {
        await TouchAgentAsync(null, ct);
        return Ok(new { status = "ok", serverTimeUtc = clock.GetUtcNow().UtcDateTime });
    }

    private async Task<IngestResultDto> IngestAsync(IList<AttendanceEventDto> events, CancellationToken ct)
    {
        var result = new IngestResultDto();
        var nowUtc = clock.GetUtcNow().UtcDateTime;

        var agentId = int.Parse(User.FindFirstValue(AgentClaims.AgentId)!);
        var agentMachine = User.FindFirstValue(AgentClaims.MachineName)!;
        var agentOs = User.FindFirstValue(AgentClaims.OS)!;

        var maxFuture = nowUtc.AddMinutes(_opt.MaxClockSkewMinutes);
        var minPast = nowUtc.AddDays(-_opt.MaxBackfillDays);

        // Pre-load the ids already stored, so a re-sent queue is deduped in one
        // query instead of a round-trip per event.
        var incomingIds = events
            .Select(e => e.ClientEventId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct()
            .ToList();

        var existingIds = incomingIds.Count == 0
            ? []
            : (await db.AttendanceEvents
                .AsNoTracking()
                .Where(e => e.ClientEventId != null && incomingIds.Contains(e.ClientEventId))
                .Select(e => e.ClientEventId!)
                .ToListAsync(ct))
              .ToHashSet(StringComparer.Ordinal);

        var seenInBatch = new HashSet<string>(StringComparer.Ordinal);
        var toAdd = new List<AttendanceEvent>();
        string? lastUsername = null;

        foreach (var dto in events)
        {
            var username = Normalize.Username(dto.Username);
            var eventType = Normalize.EventType(dto.EventType);
            var machineName = Normalize.MachineName(dto.MachineName);
            var os = Normalize.OperatingSystem(dto.OS);

            if (string.IsNullOrWhiteSpace(username))
            {
                result.Rejected++;
                result.Errors.Add("Event rejected: username is empty.");
                continue;
            }

            if (!EventTypes.IsValid(eventType))
            {
                result.Rejected++;
                result.Errors.Add($"Event rejected: '{dto.EventType}' is not a valid event type.");
                continue;
            }

            if (!OperatingSystems.IsValid(os))
            {
                result.Rejected++;
                result.Errors.Add($"Event rejected: '{dto.OS}' is not a valid OS.");
                continue;
            }

            var timestampUtc = dto.Timestamp.UtcDateTime;

            if (timestampUtc > maxFuture)
            {
                // A workstation with a badly wrong clock would otherwise poison
                // rollups for a date that has not happened yet.
                result.Rejected++;
                result.Errors.Add($"Event rejected: timestamp {timestampUtc:o} is beyond the {_opt.MaxClockSkewMinutes} minute skew allowance.");
                continue;
            }

            if (timestampUtc < minPast)
            {
                result.Rejected++;
                result.Errors.Add($"Event rejected: timestamp {timestampUtc:o} is older than the {_opt.MaxBackfillDays} day backfill limit.");
                continue;
            }

            // The agent's key identifies the machine; a body claiming a different
            // one means a stale config or a spoof attempt. Trust the key.
            if (!string.Equals(machineName, agentMachine, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "Agent {AgentMachine} reported machineName '{Reported}'; overriding with the enrolled name.",
                    agentMachine, machineName);
                machineName = agentMachine;
            }

            if (!string.Equals(os, agentOs, StringComparison.OrdinalIgnoreCase))
                os = agentOs;

            if (!string.IsNullOrWhiteSpace(dto.ClientEventId))
            {
                if (existingIds.Contains(dto.ClientEventId) || !seenInBatch.Add(dto.ClientEventId))
                {
                    result.Duplicates++;
                    continue;
                }
            }

            toAdd.Add(new AttendanceEvent
            {
                Username = username,
                EventType = eventType,
                Timestamp = timestampUtc,
                MachineName = machineName,
                OS = os,
                ReceivedAt = nowUtc,
                AgentId = agentId,
                ClientEventId = dto.ClientEventId
            });

            lastUsername = username;
        }

        if (toAdd.Count > 0)
        {
            db.AttendanceEvents.AddRange(toAdd);

            try
            {
                await db.SaveChangesAsync(ct);
                result.Accepted = toAdd.Count;
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Two agent retries raced past the pre-check and both got here.
                // The unique index on ClientEventId is the real guard; fall back
                // to inserting one at a time so good events still land.
                logger.LogInformation("Duplicate ClientEventId hit the unique index; retrying the batch row by row.");
                db.ChangeTracker.Clear();
                await InsertIndividuallyAsync(toAdd, result, ct);
            }
        }

        await TouchAgentAsync(lastUsername, ct);

        if (lastUsername is not null)
            directorySync.QueueRefresh(lastUsername);

        return result;
    }

    private async Task InsertIndividuallyAsync(List<AttendanceEvent> events, IngestResultDto result, CancellationToken ct)
    {
        foreach (var e in events)
        {
            try
            {
                db.AttendanceEvents.Add(e);
                await db.SaveChangesAsync(ct);
                result.Accepted++;
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                result.Duplicates++;
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 };

    private async Task TouchAgentAsync(string? username, CancellationToken ct)
    {
        var agentId = int.Parse(User.FindFirstValue(AgentClaims.AgentId)!);
        var nowUtc = clock.GetUtcNow().UtcDateTime;

        // ExecuteUpdate keeps the "last seen" write off the change tracker so it
        // does not interact with the event insert above.
        await db.Agents
            .Where(a => a.Id == agentId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.LastSeen, nowUtc)
                .SetProperty(a => a.Username, a => username ?? a.Username), ct);
    }
}
