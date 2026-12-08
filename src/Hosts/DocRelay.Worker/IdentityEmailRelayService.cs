using DocRelay.Identity.Infrastructure.Outbound.Delivery;

namespace DocRelay.Worker;

/// <summary>
/// Hosted loop around <see cref="IdentityEmailRelay"/> (ADR-015 Amendment A7). It drains the queue while cycles find work,
/// sleeps the poll interval when idle, and after a cycle that found the SMTP server unavailable pauses
/// <c>UnavailablePause</c>, doubling up to <c>UnavailablePauseCap</c> until a message is accepted again. A not-ready relay
/// claims nothing; the reason is logged at most once a minute (the setting or check name only). A failing cycle is logged
/// by exception type and the loop continues. On shutdown no new claim starts; a submission in flight keeps its own budget.
/// </summary>
internal sealed partial class IdentityEmailRelayService(
    IdentityEmailRelay relay, IdentityEmailRelayOptions options, ILogger<IdentityEmailRelayService> logger) : BackgroundService
{
    private static readonly TimeSpan NotReadyLogInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pause = options.UnavailablePause;
        long lastNotReadyLog = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = options.PollInterval;
            try
            {
                var report = await relay.RunOnceAsync(stoppingToken).ConfigureAwait(false);
                if (report.NotReady is { } reason && Environment.TickCount64 - lastNotReadyLog >= NotReadyLogInterval.TotalMilliseconds)
                {
                    lastNotReadyLog = Math.Max(Environment.TickCount64, 1);
                    if (reason.StartsWith("sender_disabled (invalid_configuration", StringComparison.Ordinal) || reason.StartsWith("relay_configuration_invalid", StringComparison.Ordinal))
                    {
                        LogInvalidConfiguration(logger, reason);
                    }
                    else
                    {
                        LogNotReady(logger, reason);
                    }
                }

                if (report.Claimed > 0 || report.Swept > 0)
                {
                    LogCycle(logger, report.Swept, report.Claimed, report.Accepted, report.Retried, report.DeadLettered, report.Unconfirmed);
                }

                if (report.Accepted > 0)
                {
                    pause = options.UnavailablePause;
                }

                if (report.ServerUnavailable)
                {
                    delay = pause;
                    pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, options.UnavailablePauseCap.Ticks));
                }
                else if (report.Claimed >= options.MaxMessagesPerCycle)
                {
                    continue; // more work is waiting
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
                LogCycleFailed(logger, errorType);
            }

            try
            {
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    [LoggerMessage(EventId = 43001, Level = LogLevel.Warning, Message = "Identity email relay is not ready ({Reason}); nothing is claimed")]
    private static partial void LogNotReady(ILogger logger, string reason);

    [LoggerMessage(EventId = 43010, Level = LogLevel.Error, Message = "Identity email relay configuration is invalid ({Reason}); email delivery is disabled")]
    private static partial void LogInvalidConfiguration(ILogger logger, string reason);

    [LoggerMessage(EventId = 43003, Level = LogLevel.Information,
        Message = "Identity email cycle: {Swept} swept, {Claimed} claimed, {Accepted} accepted, {Retried} retried, {DeadLettered} dead-lettered, {Unconfirmed} unconfirmed")]
    private static partial void LogCycle(ILogger logger, int swept, int claimed, int accepted, int retried, int deadLettered, int unconfirmed);

    [LoggerMessage(EventId = 43012, Level = LogLevel.Warning, Message = "Identity email cycle failed ({ErrorType}); retrying after the poll interval")]
    private static partial void LogCycleFailed(ILogger logger, string errorType);
}
