using System.Diagnostics;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Email;
using Microsoft.Extensions.Logging;

namespace DocRelay.Identity.Infrastructure.Outbound.Delivery;

/// <summary>Why the relay claimed nothing (design note §9): which event the host writes, and at which level.</summary>
public enum RelayNotReady
{
    /// <summary>Ready (or a cycle stopped for another reason).</summary>
    None,

    /// <summary>No SMTP host configured: email delivery is off (one event at start-up).</summary>
    Disabled,

    /// <summary>SMTP or relay settings are present but invalid (an Error event naming the settings, throttled).</summary>
    InvalidConfiguration,

    /// <summary>A dependency is missing or unusable: the mailer connection or the key ring (a throttled Warning).</summary>
    Unavailable,
}

/// <summary>What one relay cycle did. <see cref="NotReady"/> names the failing readiness check when nothing was claimed.</summary>
public sealed record RelayCycleReport(int Swept, int Claimed, int Accepted, int Retried, int DeadLettered, int Unconfirmed, string? NotReady, bool ServerUnavailable)
{
    public RelayNotReady NotReadyKind { get; init; }

    public static RelayCycleReport Idle(string? notReady = null, RelayNotReady kind = RelayNotReady.None) =>
        new(0, 0, 0, 0, 0, 0, notReady, ServerUnavailable: false) { NotReadyKind = kind };
}

/// <summary>
/// One cycle of the Identity email relay (ADR-015 §3, §8; Amendment A7; owner decisions D1–D5):
/// <list type="number">
/// <item>readiness — the sender is configured, the mailer connection and the relay configuration are present and valid,
/// the key ring is ready; otherwise nothing is swept or claimed;</item>
/// <item>the bounded dead-letter sweep;</item>
/// <item>up to <c>MaxMessagesPerCycle</c> times, one message at a time: claim (a monotonic stopwatch starts before it),
/// verify the payload binding, check the remaining validity conservatively, skip a superseded row, compose, check that the
/// lease still covers submission and finish, submit with the relay's own budget (not the host's stopping token), and
/// finish fenced.</item>
/// </list>
/// No transaction or connection is held across SMTP. A zero-row finish is logged and never followed by a resend. A
/// statement that throws ends the cycle (the caller logs it); nothing is retried here. Every committed claim consumes one
/// attempt.
/// </summary>
public sealed partial class IdentityEmailRelay(
    IEmailSender sender,
    IOutboundMessageQueue? queue,
    OutboundPayloadReader payloads,
    VerificationEmailComposer? composer,
    IdentityEmailRelayOptions options,
    IReadOnlyList<string> configurationProblems,
    ILogger<IdentityEmailRelay> logger)
{
    /// <summary>The kinds this relay can render; other kinds are never claimed.</summary>
    public static readonly IReadOnlyList<string> SupportedKinds = [OutboundMessageKinds.EmailVerification];

    private readonly RetryBackoffOptions _backoff = new() { Base = options.RetryBase, Cap = options.RetryCap };

    /// <summary>The failing readiness check, or null when the relay may claim.</summary>
    public string? NotReadyReason() => sender switch
    {
        { IsConfigured: false } => sender is DisabledEmailSender disabled ? $"sender_disabled ({disabled.Reason})" : "sender_disabled",
        _ when configurationProblems.Count > 0 => "relay_configuration_invalid (" + string.Join(", ", configurationProblems) + ")",
        _ when queue is null => "mailer_connection_missing",
        _ when composer is null => "portal_origin_invalid",
        _ when !payloads.IsReady => "key_ring_unavailable",
        _ => null,
    };

    /// <summary>The class of the failing readiness check (decides the event the host writes).</summary>
    public RelayNotReady NotReadyKind() => sender switch
    {
        DisabledEmailSender { Reason: EmailServiceCollectionExtensions.NotConfigured } => RelayNotReady.Disabled,
        { IsConfigured: false } => RelayNotReady.InvalidConfiguration,
        _ when configurationProblems.Count > 0 || composer is null => RelayNotReady.InvalidConfiguration,
        _ when queue is null || !payloads.IsReady => RelayNotReady.Unavailable,
        _ => RelayNotReady.None,
    };

    public async Task<RelayCycleReport> RunOnceAsync(CancellationToken stoppingToken)
    {
        if (NotReadyReason() is { } reason)
        {
            return RelayCycleReport.Idle(reason, NotReadyKind());
        }

        var cycle = new Cycle { Swept = await queue!.SweepExhaustedAsync(options.SweepBatch, stoppingToken).ConfigureAwait(false) };
        while (cycle.Claimed < options.MaxMessagesPerCycle && !stoppingToken.IsCancellationRequested && !cycle.Stop)
        {
            var clock = Stopwatch.StartNew(); // before the claim: elapsed time is never under-counted
            var message = await queue.ClaimAsync(SupportedKinds, options.Lease, stoppingToken).ConfigureAwait(false);
            if (message is null)
            {
                break;
            }

            cycle.Claimed++;
            LogClaimed(logger, message.Id, message.AttemptCount);
            await DeliverAsync(message, clock, cycle).ConfigureAwait(false);
        }

        return new RelayCycleReport(cycle.Swept, cycle.Claimed, cycle.Accepted, cycle.Retried, cycle.DeadLettered, cycle.Unconfirmed,
            cycle.NotReady, cycle.ServerUnavailable);
    }

    private async Task DeliverAsync(ClaimedOutboundMessage message, Stopwatch clock, Cycle cycle)
    {
        var read = payloads.Read(message);
        if (read.Status == PayloadReadStatus.KeyUnavailable)
        {
            await RetryOrDeadLetterAsync(message, read.Code, cycle).ConfigureAwait(false);
            if (!payloads.CheckReadyNow())
            {
                cycle.Stop = true;
                cycle.NotReady = "key_ring_unavailable";
            }

            return;
        }

        if (read.Status == PayloadReadStatus.Undeliverable)
        {
            await DeadLetterAsync(message, read.Code, cycle).ConfigureAwait(false);
            return;
        }

        var remaining = message.ExpiresAt - (message.ClaimedAt + clock.Elapsed);
        if (remaining < options.MinimumRemainingValidity)
        {
            await DeadLetterAsync(message, "expired", cycle).ConfigureAwait(false);
            return;
        }

        if (await queue!.HasNewerAsync(message, CancellationToken.None).ConfigureAwait(false))
        {
            await DeadLetterAsync(message, "superseded", cycle).ConfigureAwait(false);
            return;
        }

        var email = composer!.Compose(message, read.Token!, remaining);
        if (options.Lease - clock.Elapsed < options.SubmissionBudget + options.StatementAllowance)
        {
            cycle.Stop = true; // not enough lease left to submit and finish: let it run out, another attempt re-claims
            return;
        }

        SendOutcome outcome;
        using (var budget = new CancellationTokenSource(options.SubmissionBudget))
        {
            try
            {
                outcome = await sender.SendAsync(email, budget.Token).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // an adapter that breaks its contract: the outcome is unknown, so it is a transient, counted attempt
            catch (Exception error)
#pragma warning restore CA1031
            {
                var errorType = error.GetType().Name;
                LogSenderFailed(logger, message.Id, errorType);
                outcome = SendOutcome.Transient("sender_failed");
            }
        }

        switch (outcome.Status)
        {
            case EmailSendStatus.Accepted:
                await CompleteAsync(message, clock, cycle).ConfigureAwait(false);
                break;
            case EmailSendStatus.PermanentFailure:
                await DeadLetterAsync(message, outcome.Code, cycle).ConfigureAwait(false);
                break;
            default:
                await RetryOrDeadLetterAsync(message, outcome.Code, cycle).ConfigureAwait(false);
                if (outcome.ServerUnavailable)
                {
                    cycle.Stop = true;
                    cycle.ServerUnavailable = true;
                }

                break;
        }
    }

    private async Task CompleteAsync(ClaimedOutboundMessage message, Stopwatch clock, Cycle cycle)
    {
        if (await queue!.CompleteAsync(message, CancellationToken.None).ConfigureAwait(false))
        {
            cycle.Accepted++;
            LogAccepted(logger, message.Id, message.AttemptCount);
            return;
        }

        cycle.Unconfirmed++;
        if (message.ExpiresAt <= message.ClaimedAt + clock.Elapsed)
        {
            LogCompletionUnconfirmedExpired(logger, message.Id);
        }
        else
        {
            LogLeaseLost(logger, message.Id);
        }
    }

    private async Task RetryOrDeadLetterAsync(ClaimedOutboundMessage message, string code, Cycle cycle)
    {
        if (message.IsLastAttempt)
        {
            await DeadLetterAsync(message, code, cycle).ConfigureAwait(false);
            return;
        }

        var backoff = _backoff.Delay(message.AttemptCount, Random.Shared.NextDouble());
        if (await queue!.RetryAsync(message, backoff, code, CancellationToken.None).ConfigureAwait(false))
        {
            cycle.Retried++;
            LogRetried(logger, message.Id, code, message.AttemptCount);
        }
        else
        {
            cycle.Unconfirmed++;
            LogLeaseLost(logger, message.Id);
        }
    }

    private async Task DeadLetterAsync(ClaimedOutboundMessage message, string code, Cycle cycle)
    {
        if (await queue!.DeadLetterAsync(message, code, CancellationToken.None).ConfigureAwait(false))
        {
            cycle.DeadLettered++;
            if (code == "superseded")
            {
                LogSuperseded(logger, message.Id);
            }
            else
            {
                LogDeadLettered(logger, message.Id, code);
            }
        }
        else
        {
            cycle.Unconfirmed++;
            LogLeaseLost(logger, message.Id);
        }
    }

    private sealed class Cycle
    {
        public int Swept { get; init; }

        public int Claimed { get; set; }

        public int Accepted { get; set; }

        public int Retried { get; set; }

        public int DeadLettered { get; set; }

        public int Unconfirmed { get; set; }

        public bool Stop { get; set; }

        public bool ServerUnavailable { get; set; }

        public string? NotReady { get; set; }
    }

    [LoggerMessage(EventId = 43004, Level = LogLevel.Debug, Message = "Outbound message {MessageId} claimed (attempt {Attempt})")]
    private static partial void LogClaimed(ILogger logger, Guid messageId, int attempt);

    [LoggerMessage(EventId = 43005, Level = LogLevel.Information, Message = "Outbound message {MessageId} accepted by the SMTP server (attempt {Attempt})")]
    private static partial void LogAccepted(ILogger logger, Guid messageId, int attempt);

    [LoggerMessage(EventId = 43006, Level = LogLevel.Warning, Message = "Outbound message {MessageId} will be retried ({Code}, attempt {Attempt})")]
    private static partial void LogRetried(ILogger logger, Guid messageId, string code, int attempt);

    [LoggerMessage(EventId = 43007, Level = LogLevel.Warning, Message = "Outbound message {MessageId} dead-lettered ({Code})")]
    private static partial void LogDeadLettered(ILogger logger, Guid messageId, string code);

    [LoggerMessage(EventId = 43008, Level = LogLevel.Warning, Message = "Outbound message {MessageId}: the lease was lost before the finish; nothing is resent")]
    private static partial void LogLeaseLost(ILogger logger, Guid messageId);

    [LoggerMessage(EventId = 43010, Level = LogLevel.Information,
        Message = "Outbound message {MessageId} was not sent: a newer message for the same address is pending (superseded)")]
    private static partial void LogSuperseded(ILogger logger, Guid messageId);

    [LoggerMessage(EventId = 43014, Level = LogLevel.Warning,
        Message = "Outbound message {MessageId}: the email sender failed unexpectedly ({ErrorType}); the attempt is counted and retried")]
    private static partial void LogSenderFailed(ILogger logger, Guid messageId, string errorType);

    [LoggerMessage(EventId = 43009, Level = LogLevel.Warning,
        Message = "Outbound message {MessageId} was accepted after it expired; its completion was not recorded and it is not resent")]
    private static partial void LogCompletionUnconfirmedExpired(ILogger logger, Guid messageId);
}
