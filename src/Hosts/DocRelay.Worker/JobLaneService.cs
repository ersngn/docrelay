using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;

namespace DocRelay.Worker;

/// <summary>
/// One loop per gated lane (ADR-016 Amendment A2), beside the default lane's <see cref="JobOrchestratorService"/>, so a slow or
/// switched-off lane never holds the default lane back. Without a registered gate there is no loop. The lane's first state, open or
/// closed, is logged, then every change and every pause; failures are logged by exception type only and the loop goes on. On shutdown no
/// new job is claimed; a provider call in flight ends and is recorded under its own time limits.
/// </summary>
internal sealed partial class JobLaneService(IServiceProvider services, ILogger<JobLaneService> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(services.GetRequiredService<JobTypeRegistry>().GatedLanes.Select(lane => RunAsync(lane, stoppingToken)));

    private async Task RunAsync(JobLane lane, CancellationToken stoppingToken)
    {
        await Task.Yield(); // the first cycle never delays the host's start
        var interval = services.GetRequiredService<JobRuntimeOptions>().PollInterval;
        var reported = false;
        string? closed = null;
        DateTimeOffset? paused = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var report = await services.GetRequiredKeyedService<JobLaneRunner>(lane).RunCycleAsync(stoppingToken).ConfigureAwait(false);
                if (!reported || report.ClosedReason != closed)
                {
                    reported = true;
                    closed = report.ClosedReason;
                    if (closed is null)
                    {
                        LogOpen(logger, lane);
                    }
                    else
                    {
                        LogClosed(logger, lane, closed);
                    }
                }

                if (report.PausedUntil is { } until && until != paused)
                {
                    LogPaused(logger, lane, until);
                }

                paused = report.PausedUntil;
                if (report is { Claimed: > 0, ClosedReason: null, PausedUntil: null })
                {
                    continue; // drain the lane before sleeping
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // the loop must survive; only the exception type is logged
            catch (Exception error)
#pragma warning restore CA1031
            {
                var errorType = error.GetType().Name;
                LogFailure(logger, lane, errorType);
            }

            try
            {
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    [LoggerMessage(EventId = 46101, Level = LogLevel.Warning, Message = "Job lane {Lane} is closed ({Reason}); its jobs stay queued and use no attempt")]
    private static partial void LogClosed(ILogger logger, JobLane lane, string reason);

    [LoggerMessage(EventId = 46102, Level = LogLevel.Information, Message = "Job lane {Lane} is open")]
    private static partial void LogOpen(ILogger logger, JobLane lane);

    [LoggerMessage(EventId = 46103, Level = LogLevel.Warning, Message = "Job lane {Lane} is paused until {Until:O}: the provider is unavailable or gives no definite answers")]
    private static partial void LogPaused(ILogger logger, JobLane lane, DateTimeOffset until);

    [LoggerMessage(EventId = 46104, Level = LogLevel.Warning, Message = "Job lane {Lane}: a cycle failed ({ErrorType}); retrying after the poll interval")]
    private static partial void LogFailure(ILogger logger, JobLane lane, string errorType);
}
