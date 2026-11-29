using DocRelay.BuildingBlocks.Infrastructure.Jobs;

namespace DocRelay.Worker;

/// <summary>
/// Hosted loop around <see cref="JobOrchestrator"/> (ADR-016 §5). Each cycle claims and processes jobs. Failures
/// such as a missing configuration or an unreachable database are logged by exception type only (no message, no
/// data) and retried after the poll interval: with no configuration nothing runs, which is fail-closed.
/// </summary>
internal sealed partial class JobOrchestratorService(IServiceProvider services, ILogger<JobOrchestratorService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = services.GetRequiredService<JobRuntimeOptions>().PollInterval;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var report = await services.GetRequiredService<JobOrchestrator>().RunOnceAsync(stoppingToken).ConfigureAwait(false);
                if (report.Claimed > 0)
                {
                    LogCycle(logger, report.Claimed, report.Succeeded, report.Retried, report.DeadLettered, report.Reconciled, report.Abandoned);
                    continue; // drain the queue before sleeping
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
                LogFailure(logger, error.GetType().Name);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Job cycle: {Claimed} claimed, {Succeeded} succeeded, {Retried} retried, {Dead} dead-lettered, {Reconciled} reconciled, {Abandoned} abandoned")]
    private static partial void LogCycle(ILogger logger, int claimed, int succeeded, int retried, int dead, int reconciled, int abandoned);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job cycle failed ({ErrorType}); retrying after the poll interval")]
    private static partial void LogFailure(ILogger logger, string errorType);
}
