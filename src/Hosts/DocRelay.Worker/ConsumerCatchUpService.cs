using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DocRelay.Worker;

/// <summary>
/// The consumer catch-up loop (ADR-016 Amendment A1; U01 design §5.4). At start it reads the database time on the scheduler connection
/// and logs it: after the stop-then-start cutover, the first U01 Worker's value is the cutover instant <c>C</c>, which the operator
/// records and passes back as <c>CatchUp:CutoverInstant</c>. Then, at start and every 15 minutes, one pass: it creates missing
/// deliveries and logs the identifier-free status; with a configured cutover it also verifies the tenant effects and logs the pass
/// verdict (never complete within <see cref="ConsumerCatchUp.SettleWindow"/> of the cutover). Two consecutive complete verdicts at
/// least 15 minutes apart are the operator's stability check (condition 3), an operational confirmation, not a proof by themselves. Failures are logged by exception type only and retried next pass.
/// </summary>
internal sealed partial class ConsumerCatchUpService(IServiceProvider services, IConfiguration configuration, ILogger<ConsumerCatchUpService> logger)
    : BackgroundService
{
    public const string CutoverSetting = "CatchUp:CutoverInstant";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Startup checks (U01 design §5.4 step 1): a subscribed consumer missing from this host, or an unreadable cutover
        // instant, stops the Worker instead of running a catch-up that could never complete.
        var catchUp = services.GetRequiredService<ConsumerCatchUp>();
        catchUp.EnsureSubscriptionsRegistered();
        DateTimeOffset? cutover = null;
        if (configuration[CutoverSetting] is { Length: > 0 } text)
        {
            cutover = DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed
                : throw new InvalidOperationException($"{CutoverSetting} is not a valid date-time.");
        }

        try
        {
            var started = await services.GetRequiredService<CatchUpQueries>().DatabaseTimeAsync(stoppingToken).ConfigureAwait(false);
            LogStarted(logger, started);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
#pragma warning disable CA1031 // the loop must survive an unreachable database; only the exception type is logged
        catch (Exception error)
#pragma warning restore CA1031
        {
            LogFailure(logger, error.GetType().Name);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var report in await catchUp.RunPassAsync(cutover, stoppingToken).ConfigureAwait(false))
                {
                    Log(report, cutover);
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
                await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void Log(CatchUpPassReport report, DateTimeOffset? cutover)
    {
        if (!logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        if (!report.Ran || report.Status is not { } status)
        {
            LogSkipped(logger, report.Subscription.Consumer);
            return;
        }

        var consumer = report.Subscription.Consumer;
        long A(CatchUpBucket bucket) => status.Count(bucket, set: false);
        long S(CatchUpBucket bucket) => status.Count(bucket, set: true);
        var (unpublished, recorded, pending, dead, missing, anomalous) =
            (A(CatchUpBucket.Unpublished), A(CatchUpBucket.Recorded), A(CatchUpBucket.Pending), A(CatchUpBucket.Dead), A(CatchUpBucket.Missing), A(CatchUpBucket.Anomalous));
        var failed = report.WorkspacesFailed;
        LogPass(logger, consumer, report.WorkspacesScheduled, failed, report.DeliveriesCreated, unpublished, recorded, pending, dead, missing, anomalous);
        if (cutover is { } instant)
        {
            var (setTotal, setRecorded, setUnpublished, setPending, setDead, setMissing, setAnomalous) = (status.SetTotal, S(CatchUpBucket.Recorded),
                S(CatchUpBucket.Unpublished), S(CatchUpBucket.Pending), S(CatchUpBucket.Dead), S(CatchUpBucket.Missing), S(CatchUpBucket.Anomalous));
            var (verified, setWorkspaces, withoutEffect, withoutInbox, deadPublishes, complete) = (report.WorkspacesVerified, status.SetWorkspaces,
                report.SetWithoutEffect, report.EffectWithoutInbox, report.DeadPublishes, report.Complete == true);
            LogVerification(logger, consumer, instant, report.PassTime ?? default, setTotal, setRecorded, setUnpublished, setPending, setDead, setMissing, setAnomalous, verified,
                setWorkspaces, withoutEffect, withoutInbox, deadPublishes, complete);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Consumer catch-up started; database time {DatabaseTime:O} (record it as the cutover instant after a stop-then-start deployment)")]
    private static partial void LogStarted(ILogger logger, DateTimeOffset databaseTime);

    [LoggerMessage(Level = LogLevel.Information, Message = "Consumer catch-up pass skipped for {Consumer}: another Worker holds the pass lock")]
    private static partial void LogSkipped(ILogger logger, string consumer);

    [LoggerMessage(Level = LogLevel.Information, Message = "Consumer catch-up {Consumer}: {Workspaces} workspaces scheduled, {Failed} failed, {Created} deliveries created; all rows: unpublished {Unpublished}, recorded {Recorded}, pending {Pending}, dead {Dead}, missing {Missing}, anomalous {Anomalous}")]
    private static partial void LogPass(ILogger logger, string consumer, int workspaces, int failed, int created, long unpublished, long recorded, long pending, long dead, long missing, long anomalous);

    [LoggerMessage(Level = LogLevel.Information, Message = "Backfill verification {Consumer} before {Cutover:O} at {PassTime:O}: set {Total}, recorded {Recorded}, unpublished {Unpublished}, pending {Pending}, dead {Dead}, missing {Missing}, anomalous {Anomalous}; workspaces verified {Verified} of {SetWorkspaces}; inbox without effect {WithoutEffect}, effect without inbox {WithoutInbox}, dead publishes {DeadPublishes}; pass complete {Complete}")]
    private static partial void LogVerification(ILogger logger, string consumer, DateTimeOffset cutover, DateTimeOffset passTime, long total, long recorded, long unpublished, long pending,
        long dead, long missing, long anomalous, long verified, long setWorkspaces, long withoutEffect, long withoutInbox, long deadPublishes, bool complete);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Consumer catch-up pass failed ({ErrorType}); retrying next pass")]
    private static partial void LogFailure(ILogger logger, string errorType);
}
