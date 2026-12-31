using Attendance.Web.Options;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Attendance.Web.Services;

/// <summary>
/// Startup test-bind. A deployment that cannot reach AD can serve pages but
/// cannot log anyone in, which reads to an operator as "the app is broken" with
/// no clue why. Failing loudly at startup — before IIS reports the site healthy
/// — turns that into an obvious, actionable error in the event log.
/// </summary>
public class DirectoryStartupCheck(
    IServiceScopeFactory scopeFactory,
    IOptions<ActiveDirectoryOptions> options,
    ILogger<DirectoryStartupCheck> logger) : IHostedService
{
    private readonly ActiveDirectoryOptions _ad = options.Value;

    public async Task StartAsync(CancellationToken ct)
    {
        logger.LogInformation("Performing Active Directory test-bind against domain '{Domain}'...", _ad.Domain);

        bool ok;
        try
        {
            // IDirectoryService is scoped (it shares a lifetime with the request
            // that uses it), so a singleton hosted service must open its own scope.
            using var scope = scopeFactory.CreateScope();
            var directory = scope.ServiceProvider.GetRequiredService<IDirectoryService>();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(_ad.ConnectTimeoutSeconds));
            ok = await directory.TestConnectionAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Active Directory test-bind threw.");
            ok = false;
        }

        if (ok)
        {
            logger.LogInformation("Active Directory test-bind succeeded.");
            return;
        }

        var message =
            $"ACTIVE DIRECTORY TEST-BIND FAILED for domain '{_ad.Domain}' using service account " +
            $"'{_ad.ServiceAccountUsername}'. Check ActiveDirectory:Domain, :LdapPath, :ServiceAccountUsername, " +
            $":ServiceAccountPassword, and that the groups '{_ad.AdminGroup}' and '{_ad.HrGroup}' exist. " +
            "No user will be able to sign in until this is resolved.";

        if (_ad.FailStartupIfUnreachable)
        {
            logger.LogCritical("{Message} Startup aborted (ActiveDirectory:FailStartupIfUnreachable is true).", message);

            // Throwing from StartAsync stops the host, so the ASP.NET Core Module
            // surfaces a hard 500.30 rather than a site that looks up but rejects
            // every login.
            throw new DirectoryUnavailableException(message);
        }

        logger.LogError("{Message} Continuing anyway because ActiveDirectory:FailStartupIfUnreachable is false.", message);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Ongoing AD reachability probe exposed at /health.</summary>
public class DirectoryHealthCheck(IDirectoryService directory, IOptions<ActiveDirectoryOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var ad = options.Value;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(ad.ConnectTimeoutSeconds));

            return await directory.TestConnectionAsync(timeout.Token)
                ? HealthCheckResult.Healthy($"Bound to domain '{ad.Domain}'.")
                : HealthCheckResult.Unhealthy($"Cannot bind to domain '{ad.Domain}' or a configured role group is missing.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy($"Active Directory probe threw: {ex.Message}", ex);
        }
    }
}
