using System.Security.Claims;
using System.Text.Encodings.Web;
using Attendance.Data;
using Attendance.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Attendance.Web.Security;

public class AgentApiKeyOptions : AuthenticationSchemeOptions
{
    public const string SchemeName = "AgentApiKey";
    public const string HeaderName = "X-Api-Key";
}

public static class AgentClaims
{
    public const string AgentId = "agent:id";
    public const string MachineName = "agent:machine";
    public const string OS = "agent:os";
}

/// <summary>
/// Authenticates agent requests from the X-Api-Key header. Populates the agent
/// id / machine / OS as claims so the ingestion controller can bind an event to
/// its reporting machine without trusting the request body.
/// </summary>
public class AgentApiKeyAuthenticationHandler(
    IOptionsMonitor<AgentApiKeyOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    AttendanceDbContext db,
    ApiKeyService keys) : AuthenticationHandler<AgentApiKeyOptions>(options, loggerFactory, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(AgentApiKeyOptions.HeaderName, out var header))
            return AuthenticateResult.NoResult();

        var presented = header.ToString();

        if (!keys.TryParse(presented, out var keyId, out var secret))
            return AuthenticateResult.Fail("Malformed API key.");

        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.KeyId == keyId);
        if (agent is null)
        {
            Logger.LogWarning("Rejected agent request: unknown key id {KeyId} from {Ip}", keyId, Request.HttpContext.Connection.RemoteIpAddress);
            return AuthenticateResult.Fail("Unknown API key.");
        }

        if (!keys.Verify(secret, agent.ApiKeySalt, agent.ApiKeyHash))
        {
            Logger.LogWarning("Rejected agent request: bad secret for machine {Machine}", agent.MachineName);
            return AuthenticateResult.Fail("Invalid API key.");
        }

        if (!agent.Enabled)
        {
            Logger.LogWarning("Rejected agent request: agent {Machine} is revoked.", agent.MachineName);
            return AuthenticateResult.Fail("This agent has been revoked.");
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, agent.Id.ToString()),
                new Claim(ClaimTypes.Name, agent.MachineName),
                new Claim(AgentClaims.AgentId, agent.Id.ToString()),
                new Claim(AgentClaims.MachineName, agent.MachineName),
                new Claim(AgentClaims.OS, agent.OS),
            ],
            Scheme.Name);

        var principal = new ClaimsPrincipal(identity);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        // Plain 401 with no redirect — agents speak JSON, not HTML login forms.
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = AgentApiKeyOptions.SchemeName;
        return Task.CompletedTask;
    }
}
