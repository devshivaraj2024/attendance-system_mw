using Attendance.Data;
using Attendance.Data.Entities;
using Attendance.Web.Models;
using Attendance.Web.Options;
using Attendance.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Attendance.Web.Controllers.Api;

[ApiController]
[Route("api/agents")]
// Agents are not browsers: they authenticate with an explicit key header and
// carry no ambient cookie, so there is no CSRF surface to protect. The global
// AutoValidateAntiforgeryToken filter would otherwise 400 every agent POST.
[IgnoreAntiforgeryToken]
public class AgentsApiController(
    AttendanceDbContext db,
    ApiKeyService keys,
    IOptions<AgentOptions> agentOptions,
    TimeProvider clock,
    ILogger<AgentsApiController> logger) : ControllerBase
{
    private readonly AgentOptions _opt = agentOptions.Value;

    /// <summary>
    /// Self-enrolment. A freshly imaged machine presents the shared install key
    /// baked into its MSI/.deb config and receives its own per-machine key.
    ///
    /// This is what makes a GPO/Intune push practical: one key in the package,
    /// no per-machine provisioning step, and the shared key can be retired after
    /// the rollout without touching the machines that already enrolled.
    /// </summary>
    [HttpPost("enroll")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(EnrollResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> Enroll([FromBody] EnrollRequestDto dto, CancellationToken ct)
    {
        var remoteIp = HttpContext.Connection.RemoteIpAddress;

        if (!_opt.EnrollmentEnabled)
        {
            logger.LogWarning("Enrolment attempt from {Ip} while enrolment is disabled.", remoteIp);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Agent enrolment is disabled." });
        }

        if (string.IsNullOrWhiteSpace(_opt.InstallKey))
        {
            logger.LogError("Enrolment attempted but Agents:InstallKey is not configured.");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Agent enrolment is not configured on this server." });
        }

        if (!ApiKeyService.FixedTimeEquals(dto.InstallKey, _opt.InstallKey))
        {
            logger.LogWarning("Enrolment rejected for machine '{Machine}' from {Ip}: bad install key.", dto.MachineName, remoteIp);
            return Unauthorized(new { error = "Invalid install key." });
        }

        var machineName = Normalize.MachineName(dto.MachineName);
        var os = Normalize.OperatingSystem(dto.OS);

        if (string.IsNullOrWhiteSpace(machineName))
            return BadRequest(new { error = "machineName is required." });

        if (!OperatingSystems.IsValid(os))
            return BadRequest(new { error = $"'{dto.OS}' is not a valid OS. Expected 'windows' or 'linux'." });

        var existing = await db.Agents.FirstOrDefaultAsync(a => a.MachineName == machineName && a.OS == os, ct);
        var issued = keys.Issue();
        var nowUtc = clock.GetUtcNow().UtcDateTime;

        if (existing is not null)
        {
            if (!_opt.AllowReEnrollment)
            {
                logger.LogWarning("Re-enrolment refused for already-enrolled machine '{Machine}'.", machineName);
                return Conflict(new { error = "This machine is already enrolled and re-enrolment is disabled." });
            }

            // Re-imaged machine: replace the key rather than orphaning the row,
            // so the event history stays attached to the same agent.
            existing.KeyId = issued.KeyId;
            existing.ApiKeyHash = issued.Hash;
            existing.ApiKeySalt = issued.Salt;
            existing.KeyVersion++;
            existing.KeyRotatedAt = nowUtc;
            existing.Enabled = true;
            existing.AgentVersion = dto.AgentVersion;

            await db.SaveChangesAsync(ct);

            logger.LogInformation("Machine '{Machine}' re-enrolled; key version now {Version}.", machineName, existing.KeyVersion);

            return Ok(new EnrollResponseDto
            {
                ApiKey = issued.PlainText,
                KeyId = issued.KeyId,
                AgentId = existing.Id,
                MachineName = existing.MachineName
            });
        }

        var agent = new Agent
        {
            MachineName = machineName,
            OS = os,
            KeyId = issued.KeyId,
            ApiKeyHash = issued.Hash,
            ApiKeySalt = issued.Salt,
            EnrolledAt = nowUtc,
            Enabled = true,
            KeyVersion = 1,
            AgentVersion = dto.AgentVersion
        };

        db.Agents.Add(agent);
        await db.SaveChangesAsync(ct);

        logger.LogInformation("Machine '{Machine}' ({OS}) enrolled as agent {Id}.", machineName, os, agent.Id);

        return Ok(new EnrollResponseDto
        {
            ApiKey = issued.PlainText,
            KeyId = issued.KeyId,
            AgentId = agent.Id,
            MachineName = agent.MachineName
        });
    }
}
