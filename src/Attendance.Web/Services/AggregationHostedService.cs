using Attendance.Data;
using Attendance.Data.Entities;
using Attendance.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Attendance.Web.Services;

/// <summary>
/// Runs the aggregation pass on a timer. One pass at a time — the timer never
/// overlaps itself, so a pass that outruns the interval simply delays the next
/// one rather than racing it.
/// </summary>
public class AggregationHostedService(
    IServiceScopeFactory scopeFactory,
    IOptions<AggregationOptions> options,
    ILogger<AggregationHostedService> logger) : BackgroundService
{
    private readonly AggregationOptions _opt = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_opt.Enabled)
        {
            logger.LogWarning("Aggregation is disabled by configuration; rollup tables will not be updated.");
            return;
        }

        logger.LogInformation("Aggregation service started; interval {Interval} minutes, time zone {Tz}.",
            _opt.IntervalMinutes, _opt.TimeZone ?? TimeZoneInfo.Local.Id);

        // Let the app finish starting and serving before the first pass.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
        catch (OperationCanceledException) { return; }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(_opt.IntervalMinutes));

        do
        {
            await RunOnceAsync(stoppingToken);
        }
        while (await SafeWaitAsync(timer, stoppingToken));
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var aggregator = scope.ServiceProvider.GetRequiredService<AttendanceAggregator>();

            var summary = await aggregator.RunAsync(ct);

            if (summary.DaysRecomputed > 0)
            {
                logger.LogInformation(
                    "Aggregation pass complete: {Days} days, {Weeks} weeks, {Months} months; watermark now {Watermark}.",
                    summary.DaysRecomputed, summary.WeeksRecomputed, summary.MonthsRecomputed, summary.HighWatermark);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down; not an error.
        }
        catch (Exception ex)
        {
            // Never let a bad pass kill the service — the next tick retries, and
            // the watermark is only advanced on success so nothing is skipped.
            logger.LogError(ex, "Aggregation pass failed; will retry at the next interval.");
            await RecordFailureAsync(ex, ct);
        }
    }

    private async Task RecordFailureAsync(Exception ex, CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();

            var state = await db.AggregationState.FirstOrDefaultAsync(s => s.Id == AggregationState.SingletonId, ct);
            if (state is null) return;

            state.LastRunUtc = DateTime.UtcNow;
            state.LastError = ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception inner)
        {
            logger.LogError(inner, "Could not record the aggregation failure to the database.");
        }
    }

    private static async Task<bool> SafeWaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
