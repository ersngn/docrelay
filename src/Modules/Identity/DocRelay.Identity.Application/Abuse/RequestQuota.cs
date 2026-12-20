using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Domain.Abuse;

namespace DocRelay.Identity.Application.Abuse;

/// <summary>
/// The shared per-client quota of the anonymous Identity operations (ADR-015 Amendment A6), consumed before the use case
/// runs.
/// <list type="bullet">
/// <item>The operation's own readiness first: when its keys are not configured the answer is
/// <see cref="QuotaOutcome.Unavailable"/> and the store is never touched (the partition key derives from those keys).</item>
/// <item>Then one permit in its own control-plane transaction (unscoped, committed), so the count holds whatever the
/// use case does afterwards. Provider and commit failures propagate: the caller answers 500 and the use case never
/// runs; an ambiguous commit may have consumed the permit, which errs toward limiting.</item>
/// </list>
/// </summary>
public sealed class RequestQuota(IVerificationReadiness readiness, IControlPlaneTransaction transaction, IRequestQuotaStore store)
{
    public async Task<QuotaDecision> ConsumeAsync(
        RequestQuotaOperation operation, string clientPartition, int permitLimit, TimeSpan window, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(clientPartition);
        if (!RequestQuotaPolicy.IsValidLimit(permitLimit, window))
        {
            throw new ArgumentOutOfRangeException(nameof(permitLimit), "The quota limit or window is outside the supported range.");
        }

        // Verification and sign-in need only the token key (the partition key derives from it); issuance needs the
        // outbound key ring too.
        var ready = operation is RequestQuotaOperation.VerifyEmail or RequestQuotaOperation.SignIn
            or RequestQuotaOperation.SignInAccount or RequestQuotaOperation.SignInAccountClient
            or RequestQuotaOperation.MfaVerify or RequestQuotaOperation.StepUpSession or RequestQuotaOperation.MfaConfirmSession
            ? readiness.CanVerify
            : readiness.CanIssueVerification;
        if (!ready)
        {
            return QuotaDecision.Unavailable;
        }

        var consumed = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
            TransactionOutcome.Commit(await store.ConsumeAsync(operation, clientPartition, permitLimit, window, ct).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
        return RequestQuotaPolicy.IsWithinLimit(consumed.PermitsUsed, permitLimit)
            ? QuotaDecision.Allowed
            : QuotaDecision.Limited(RequestQuotaPolicy.RetryAfter(consumed.WindowEndsAt, consumed.Now, window));
    }
}
