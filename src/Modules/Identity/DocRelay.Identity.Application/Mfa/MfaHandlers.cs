using System.Security.Cryptography;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Application.Sessions;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Domain.Mfa;

namespace DocRelay.Identity.Application.Mfa;

/// <summary>Lifetimes of I04 (design §5.6, §5.9, §5.10, §5.11).</summary>
public static class MfaLifetimes
{
    public static readonly TimeSpan Challenge = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Setup = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Grant = TimeSpan.FromMinutes(5);

    /// <summary>A replacement session needs at least this much of the original absolute lifetime left.</summary>
    public static readonly TimeSpan MinimumReplacement = TimeSpan.FromSeconds(60);

    public const int MaxChallengeFailures = 5;
}

/// <summary>
/// <c>verifySignInMfa</c> (I04 design §5.6): the challenge is read unlocked to learn the account; the browser binding is
/// compared before anything account-related (a mismatch is the same 401, counted only by the per-client quota at the
/// edge); then one always-committed transaction: account lock, challenge lock, the challenge's state (unconsumed,
/// unexpired, fewer than five failures, the account's current stamp, MFA still active), the factor's budget, the code.
/// Success consumes the challenge, revokes the challenge's replaced session and the presented one, and stages the new
/// session; a wrong code records the challenge's and the budget's failure. Every refusal is the same 401.
/// </summary>
public sealed class VerifySignInMfaHandler(
    IMfaStore store, SecondFactorCheck factors, ISessionStore sessions, AccountAdmission admission, IVerificationClock clock,
    IControlPlaneTransaction transaction)
    : ICommandHandler<VerifySignInMfaCommand, Limitable<CreatedSession>>
{
    public async Task<Result<Limitable<CreatedSession>>> HandleAsync(VerifySignInMfaCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.ChallengeId is not { } challengeId || command.BindingSecret is not { Length: 32 } binding)
        {
            return MfaErrors.SignInRefused;
        }

        var peek = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.UnscopedRollbackOnly, async ct =>
            TransactionOutcome.Rollback(await store.PeekChallengeAsync(challengeId, ct).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);
        if (peek is not { } found || !CryptographicOperations.FixedTimeEquals(found.BindingHash, SHA256.HashData(binding)))
        {
            return MfaErrors.SignInRefused;
        }

        // I04-SEC-01: admitted after the binding matched and before the code is evaluated (the refusal says nothing about it).
        using var lease = admission.TryEnter(AdmissionOperation.VerifySignInMfa, found.UserId);
        if (lease is null)
        {
            return AccountAdmission.Refused;
        }

        return await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
            TransactionOutcome.Commit(await VerifyAsync(found.UserId, challengeId, command, ct).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<Result<Limitable<CreatedSession>>> VerifyAsync(Guid userId, Guid challengeId, VerifySignInMfaCommand command, CancellationToken ct)
    {
        var account = await store.LockAccountAsync(userId, ct).ConfigureAwait(false);
        var challenge = await store.LockChallengeAsync(challengeId, ct).ConfigureAwait(false);
        var now = await clock.UtcNowAsync(ct).ConfigureAwait(false);
        if (account is not { EmailConfirmed: true } || challenge is null || challenge.UserId != account.Id || challenge.Consumed
            || challenge.ExpiresAt <= now || challenge.FailedAttempts >= MfaLifetimes.MaxChallengeFailures
            || !CryptographicOperations.FixedTimeEquals(challenge.StampHash, SecurityStamps.Hash(account.SecurityStamp))
            || !await MfaState.IsActiveAsync(store, account, ct).ConfigureAwait(false))
        {
            return MfaErrors.SignInEnded; // terminal: the endpoint also deletes the challenge cookie
        }

        var check = await factors.CheckAsync(account.Id, command.Code!, now, ct).ConfigureAwait(false);
        switch (check.Result)
        {
            case FactorResult.Limited:
                return Limitable<CreatedSession>.Limited(check.RetryAfter);
            case FactorResult.Failed:
                await store.FailChallengeAsync(challengeId, ct).ConfigureAwait(false);
                return challenge.FailedAttempts + 1 >= MfaLifetimes.MaxChallengeFailures ? MfaErrors.SignInEnded : MfaErrors.SignInRefused;
            case FactorResult.SecretUnavailable:
                return MfaErrors.SignInRefused;
        }

        await store.ConsumeChallengeAsync(challengeId, now, ct).ConfigureAwait(false);
        if (challenge.ReplacedSessionId is { } replaced && replaced != command.PresentedSessionId)
        {
            await sessions.RevokeAsync(replaced, now, ct).ConfigureAwait(false);
        }

        var created = await sessions.CreateAsync(account.Id, account.SecurityStamp, challenge.RememberMe, command.PresentedSessionId, ct).ConfigureAwait(false);
        return Limitable<CreatedSession>.Of(created);
    }
}

/// <summary>Whether MFA is active for an account: fail closed from the flag or an active authenticator (design §5.6).</summary>
public static class MfaState
{
    public static async Task<bool> IsActiveAsync(IMfaStore store, LockedAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(account);
        return account.TwoFactorEnabled
               || await store.FindAuthenticatorAsync(account.Id, cancellationToken).ConfigureAwait(false) is { Active: true };
    }
}

/// <summary>
/// <c>beginMfaSetup</c> (design §5.9): under the account lock a live <c>mfa.setup</c> grant of this session is required
/// (403 otherwise), MFA must be off (409); then the grant is consumed, an older pending setup of the session superseded,
/// and a new ring-protected secret stored for 10 minutes. The Key URI is returned once.
/// </summary>
public sealed class BeginMfaSetupHandler(
    IMfaStore store, IMfaSecretProtector protector, AccountAdmission admission, IVerificationClock clock, IControlPlaneTransaction transaction)
    : ICommandHandler<BeginMfaSetupCommand, MfaSetupView>
{
    public async Task<Result<MfaSetupView>> HandleAsync(BeginMfaSetupCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        using var lease = admission.TryEnter(AdmissionOperation.BeginMfaSetup, command.AccountId);
        if (lease is null)
        {
            return AccountAdmission.Refused;
        }

        return await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            var account = await store.LockAccountAsync(command.AccountId, ct).ConfigureAwait(false);
            var now = await clock.UtcNowAsync(ct).ConfigureAwait(false);
            if (account is null)
            {
                return TransactionOutcome.Rollback<Result<MfaSetupView>>(Error.Forbidden);
            }

            var key = new GrantKey(command.SessionId, StepUpActions.MfaSetup, null);
            var validity = SessionValidity.For(account, now);
            if (!await store.HasGrantAsync(key, validity, ct).ConfigureAwait(false))
            {
                return TransactionOutcome.Rollback<Result<MfaSetupView>>(MfaErrors.StepUpRequired);
            }

            if (await MfaState.IsActiveAsync(store, account, ct).ConfigureAwait(false))
            {
                return TransactionOutcome.Rollback<Result<MfaSetupView>>(MfaErrors.StateConflict);
            }

            if (!await store.ConsumeGrantAsync(key, validity, ct).ConfigureAwait(false))
            {
                return TransactionOutcome.Rollback<Result<MfaSetupView>>(MfaErrors.StepUpRequired);
            }

            var secret = Totp.NewSecret();
            try
            {
                var setupId = Guid.CreateVersion7();
                var expires = now + MfaLifetimes.Setup;
                await store.SupersedeSetupsAsync(command.SessionId, now, ct).ConfigureAwait(false);
                await store.AddSetupAsync(setupId, account.Id, command.SessionId, protector.Protect(account.Id, secret), expires, ct).ConfigureAwait(false);
                return TransactionOutcome.Commit<Result<MfaSetupView>>(new MfaSetupView(setupId, Totp.KeyUri(secret, account.Email), expires));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
            }
        }, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// <c>confirmMfa</c> (design §5.9): the per-session quota; then under the account lock MFA must still be off, the setup
/// live, unexpired and created by this session, the session valid with at least a minute of its lifetime left (409
/// otherwise). The code is checked against the pending secret (it spends only the per-session quota). Success, in one
/// transaction: the authenticator (conditional upsert), the flag and a new stamp, ten new recovery codes (earlier ones
/// revoked), the setup consumed, every other session revoked and the current one replaced (same absolute expiry).
/// </summary>
public sealed class ConfirmMfaHandler(
    IMfaStore store, IMfaSecretProtector protector, IRecoveryCodeHasher hasher, ISessionStore sessions, RequestQuota quota,
    AccountAdmission admission, IVerificationClock clock, IControlPlaneTransaction transaction)
    : ICommandHandler<ConfirmMfaCommand, Limitable<ConfirmedMfa>>
{
    public async Task<Result<Limitable<ConfirmedMfa>>> HandleAsync(ConfirmMfaCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        using var lease = admission.TryEnter(AdmissionOperation.ConfirmMfa, command.AccountId); // before the quota: a refusal spends nothing
        if (lease is null)
        {
            return AccountAdmission.Refused;
        }

        var permit = await quota.ConsumeAsync(MfaQuotas.Confirm, command.SessionId.ToString("N"), command.Quota.PermitLimit, command.Quota.Window,
            cancellationToken).ConfigureAwait(false);
        if (permit.Outcome == QuotaOutcome.Limited)
        {
            return Limitable<ConfirmedMfa>.Limited(permit.RetryAfter);
        }

        if (permit.Outcome != QuotaOutcome.Allowed)
        {
            return MfaErrors.Unavailable;
        }

        return await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            var result = await ConfirmAsync(command, ct).ConfigureAwait(false);
            return result.IsSuccess
                ? TransactionOutcome.Commit<Result<Limitable<ConfirmedMfa>>>(Limitable<ConfirmedMfa>.Of(result.Value))
                : TransactionOutcome.Rollback<Result<Limitable<ConfirmedMfa>>>(result.Error);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Result<ConfirmedMfa>> ConfirmAsync(ConfirmMfaCommand command, CancellationToken ct)
    {
        var account = await store.LockAccountAsync(command.AccountId, ct).ConfigureAwait(false);
        var now = await clock.UtcNowAsync(ct).ConfigureAwait(false);
        if (account is null || await MfaState.IsActiveAsync(store, account, ct).ConfigureAwait(false))
        {
            return MfaErrors.StateConflict;
        }

        var setup = await store.FindSetupAsync(command.SetupId!.Value, account.Id, ct).ConfigureAwait(false);
        var expiry = await store.ValidSessionExpiryAsync(command.SessionId, SessionValidity.For(account, now), ct).ConfigureAwait(false);
        if (setup is not { Live: true } || setup.SessionId != command.SessionId || setup.ExpiresAt <= now
            || expiry is not { } sessionExpiry || sessionExpiry - now < MfaLifetimes.MinimumReplacement)
        {
            return MfaErrors.StateConflict;
        }

        if (protector.TryUnprotect(account.Id, setup.ProtectedSecret) is not { } secret)
        {
            return MfaErrors.Unavailable;
        }

        long? step;
        try
        {
            step = Totp.Match(secret, command.Code!, Totp.StepAt(now));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }

        if (step is not { } matched)
        {
            return MfaErrors.InvalidCredentials;
        }

        if (!await store.EnableAuthenticatorAsync(account.Id, setup.ProtectedSecret, matched, now, ct).ConfigureAwait(false))
        {
            return MfaErrors.StateConflict;
        }

        var stamp = SecurityStamps.New();
        await store.SetTwoFactorAsync(account.Id, enabled: true, stamp, ct).ConfigureAwait(false);
        await store.RevokeRecoveryCodesAsync(account.Id, now, ct).ConfigureAwait(false);
        var codes = Enumerable.Range(0, SecondFactorShape.RecoveryCodesPerEnrolment).Select(static _ => SecondFactorShape.NewRecoveryCode()).ToList();
        await store.AddRecoveryCodesAsync(account.Id, [.. codes.Select(c => hasher.Hash(account.Id, c))], ct).ConfigureAwait(false);
        await store.ConsumeSetupAsync(setup.Id, now, ct).ConfigureAwait(false);
        await store.RevokeOtherSessionsAsync(account.Id, command.SessionId, now, ct).ConfigureAwait(false);
        var replacement = await sessions.ReplaceAsync(command.SessionId, account.Id, stamp, now, MfaLifetimes.MinimumReplacement, ct).ConfigureAwait(false);
        return replacement is null ? MfaErrors.StateConflict : new ConfirmedMfa(codes, replacement);
    }
}

/// <summary>
/// <c>disableMfa</c> (design §5.11, option A; I04-SEC-01 §3), one transaction, committed except for a lost race: the account lock; a live
/// <c>mfa.disable</c> grant checked first (403; nothing evaluated); MFA active (409); the session's remaining lifetime
/// (409); the factor's budget (429); the code. A wrong code commits only its failure record (the grant stays unconsumed;
/// the budget bounds retries). A correct code consumes the grant and disables MFA: the authenticator, the remaining
/// recovery codes, the flag and a new stamp, every other session revoked and the current one replaced. When the presented
/// session was revoked without the account lock (a sign-out, or a rotation by a sign-in) after the checks — the grant
/// consumption (W1) or the replacement (W2) then affects no row — the answer is 409 and the whole transaction rolls back.
/// </summary>
public sealed class DisableMfaHandler(
    IMfaStore store, SecondFactorCheck factors, ISessionStore sessions, AccountAdmission admission, IVerificationClock clock,
    IControlPlaneTransaction transaction) : ICommandHandler<DisableMfaCommand, Limitable<CreatedSession>>
{
    public async Task<Result<Limitable<CreatedSession>>> HandleAsync(DisableMfaCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        using var lease = admission.TryEnter(AdmissionOperation.DisableMfa, command.AccountId);
        if (lease is null)
        {
            return AccountAdmission.Refused;
        }

        return await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            var (result, conflict) = await DisableAsync(command, ct).ConfigureAwait(false);
            // I04-SEC-01 §3: only the lost race against a revocation of the presented session rolls back (W1, W2); every
            // other outcome commits, so a wrong code's failure record is never discarded.
            return conflict ? TransactionOutcome.Rollback(result) : TransactionOutcome.Commit(result);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(Result<Limitable<CreatedSession>> Result, bool Conflict)> DisableAsync(DisableMfaCommand command, CancellationToken ct)
    {
        var account = await store.LockAccountAsync(command.AccountId, ct).ConfigureAwait(false);
        var now = await clock.UtcNowAsync(ct).ConfigureAwait(false);
        if (account is null)
        {
            return (Error.Forbidden, false);
        }

        var key = new GrantKey(command.SessionId, StepUpActions.MfaDisable, null);
        var validity = SessionValidity.For(account, now);
        if (!await store.HasGrantAsync(key, validity, ct).ConfigureAwait(false))
        {
            return (MfaErrors.StepUpRequired, false);
        }

        if (!await MfaState.IsActiveAsync(store, account, ct).ConfigureAwait(false))
        {
            return (MfaErrors.StateConflict, false);
        }

        if (await store.ValidSessionExpiryAsync(command.SessionId, validity, ct).ConfigureAwait(false) is not { } expiry
            || expiry - now < MfaLifetimes.MinimumReplacement)
        {
            return (MfaErrors.StateConflict, false);
        }

        var check = await factors.CheckAsync(account.Id, command.Code!, now, ct).ConfigureAwait(false);
        if (check.Result == FactorResult.Limited)
        {
            return (Limitable<CreatedSession>.Limited(check.RetryAfter), false);
        }

        if (check.Result != FactorResult.Verified)
        {
            return (MfaErrors.InvalidCredentials, false); // the failure record (if any) commits with this outcome
        }

        if (!await store.ConsumeGrantAsync(key, validity, ct).ConfigureAwait(false))
        {
            return (MfaErrors.StateConflict, true); // W1: the presented session was revoked after the checks above
        }

        var stamp = SecurityStamps.New();
        await store.DisableAuthenticatorAsync(account.Id, now, ct).ConfigureAwait(false);
        await store.RevokeRecoveryCodesAsync(account.Id, now, ct).ConfigureAwait(false);
        await store.SetTwoFactorAsync(account.Id, enabled: false, stamp, ct).ConfigureAwait(false);
        await store.RevokeOtherSessionsAsync(account.Id, command.SessionId, now, ct).ConfigureAwait(false);
        var replacement = await sessions.ReplaceAsync(command.SessionId, account.Id, stamp, now, MfaLifetimes.MinimumReplacement, ct).ConfigureAwait(false);
        return replacement is null
            ? (MfaErrors.StateConflict, true) // W2: the revoking update found the presented session already revoked
            : (Limitable<CreatedSession>.Of(replacement), false);
    }
}

/// <summary>
/// <c>stepUp</c> (design §5.10): the per-session quota; the action and resource checked against the closed table (400);
/// then one always-committed transaction under the account lock: when the action needs a factor and MFA is active, the
/// factor's budget before the password (429 without evaluating the password); the password (RS-32 by the account's
/// normalized email); the factor; success supersedes the live grant for the same key and inserts a new one for 5
/// minutes. Any wrong password or code is the same 422 (a wrong code also records its failure).
/// </summary>
public sealed class StepUpHandler(
    IMfaStore store, SecondFactorCheck factors, ICredentialStore credentials, IPasswordVerifier passwords, RequestQuota quota,
    AccountAdmission admission, IVerificationClock clock, IControlPlaneTransaction transaction)
    : ICommandHandler<StepUpCommand, Limitable<StepUpGranted>>
{
    public async Task<Result<Limitable<StepUpGranted>>> HandleAsync(StepUpCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        using var lease = admission.TryEnter(AdmissionOperation.StepUp, command.AccountId); // before the quota: a refusal spends nothing
        if (lease is null)
        {
            return AccountAdmission.Refused;
        }

        var permit = await quota.ConsumeAsync(MfaQuotas.StepUp, command.SessionId.ToString("N"), command.Quota.PermitLimit, command.Quota.Window,
            cancellationToken).ConfigureAwait(false);
        if (permit.Outcome == QuotaOutcome.Limited)
        {
            return Limitable<StepUpGranted>.Limited(permit.RetryAfter);
        }

        if (permit.Outcome != QuotaOutcome.Allowed)
        {
            return MfaErrors.Unavailable;
        }

        var rule = StepUpActions.Default.Find(command.Action)!; // the validator admits only known actions and resources
        return await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
            TransactionOutcome.Commit(await StepUpAsync(command, rule, ct).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);
    }

    private async Task<Result<Limitable<StepUpGranted>>> StepUpAsync(StepUpCommand command, StepUpActionRule rule, CancellationToken ct)
    {
        var account = await store.LockAccountAsync(command.AccountId, ct).ConfigureAwait(false);
        var now = await clock.UtcNowAsync(ct).ConfigureAwait(false);
        if (account is null || await store.ValidSessionExpiryAsync(command.SessionId, SessionValidity.For(account, now), ct).ConfigureAwait(false) is null)
        {
            return Error.Forbidden;
        }

        var factorNeeded = rule.FactorAtStepUp && await MfaState.IsActiveAsync(store, account, ct).ConfigureAwait(false);
        if (!factorNeeded && command.MfaCode is not null)
        {
            return MfaErrors.Field("mfaCode", FieldErrorCodes.Invalid);
        }

        if (factorNeeded && command.MfaCode is { } presented
            && await factors.RetryAfterAsync(account.Id, SecondFactorCheck.KindOf(presented), now, ct).ConfigureAwait(false) is { } wait)
        {
            return Limitable<StepUpGranted>.Limited(wait);
        }

        var credential = await credentials.FindAsync(account.NormalizedEmail, ct).ConfigureAwait(false);
        if (credential is null || credential.AccountId != account.Id || !passwords.Verify(credential.PasswordHash, command.Password!))
        {
            return MfaErrors.InvalidCredentials;
        }

        if (factorNeeded)
        {
            if (command.MfaCode is not { } code)
            {
                return MfaErrors.InvalidCredentials;
            }

            var check = await factors.CheckAsync(account.Id, code, now, ct).ConfigureAwait(false);
            if (check.Result == FactorResult.Limited)
            {
                return Limitable<StepUpGranted>.Limited(check.RetryAfter);
            }

            if (check.Result != FactorResult.Verified)
            {
                return MfaErrors.InvalidCredentials;
            }
        }

        var key = new GrantKey(command.SessionId, rule.Name, command.ResourceId);
        var expires = now + MfaLifetimes.Grant;
        await store.SupersedeGrantsAsync(key, now, ct).ConfigureAwait(false);
        await store.AddGrantAsync(key, account.Id, expires, ct).ConfigureAwait(false);
        return Limitable<StepUpGranted>.Of(new StepUpGranted(rule.Name, expires));
    }
}

/// <summary>
/// <c>revokeSession</c> (design §5.12; I04-SEC-02 §2.2): an unlocked, rollback-only pre-read first — a target that is not
/// a currently valid session of the caller (unknown, another user's, revoked, expired, idle or of an earlier stamp) is the
/// same 404 at once, without admission, lock or write (validity never comes back). A valid target takes a Revocation slot
/// (independent of the account's other operations), then under the account lock the caller's session is revoked — that
/// locked check stays the authority (a raced revocation is still 404). The value says whether it was the current one.
/// </summary>
public sealed class RevokeSessionHandler(IMfaStore store, AccountAdmission admission, IVerificationClock clock, IControlPlaneTransaction transaction)
    : ICommandHandler<RevokeSessionCommand, bool>
{
    public async Task<Result<bool>> HandleAsync(RevokeSessionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var valid = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.UnscopedRollbackOnly, async ct =>
        {
            var current = await store.FindAccountAsync(command.AccountId, ct).ConfigureAwait(false);
            var now = await clock.UtcNowAsync(ct).ConfigureAwait(false);
            return TransactionOutcome.Rollback(current is not null
                && await store.ValidSessionExpiryAsync(command.TargetSessionId, SessionValidity.For(current, now), ct).ConfigureAwait(false) is not null);
        }, cancellationToken).ConfigureAwait(false);
        if (!valid)
        {
            return Error.NotFound;
        }

        using var lease = admission.TryEnter(AdmissionOperation.RevokeSession, command.AccountId);
        if (lease is null)
        {
            return AccountAdmission.Refused;
        }

        return await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            var account = await store.LockAccountAsync(command.AccountId, ct).ConfigureAwait(false);
            var now = await clock.UtcNowAsync(ct).ConfigureAwait(false);
            return account is not null
                   && await store.RevokeOwnSessionAsync(command.TargetSessionId, SessionValidity.For(account, now), now, ct).ConfigureAwait(false)
                ? TransactionOutcome.Commit<Result<bool>>(command.TargetSessionId == command.SessionId)
                : TransactionOutcome.Rollback<Result<bool>>(Error.NotFound);
        }, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary><c>listSessions</c> (design §5.12): the caller's valid sessions, newest first, cursor-paged (bound to the actor).</summary>
public sealed class ListSessionsHandler(IMfaStore store, ICurrentActor actor, ICursorProtector cursors, IVerificationClock clock, IControlPlaneTransaction transaction)
    : IQueryHandler<ListSessionsQuery, Page<SessionView>>
{
    public const string ListName = "identity.sessions";
    public const string Sort = "id.desc";

    public async Task<Result<Page<SessionView>>> HandleAsync(ListSessionsQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var binding = DirectoryCursorBinding.ForActor(actor, ListName, FilterDigest.None, Sort);
        var start = CursorPaging.Start(cursors, query.Page, binding);
        if (!start.IsSuccess)
        {
            return start.Error;
        }

        var rows = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.UnscopedRollbackOnly, async ct =>
        {
            var account = await store.FindAccountAsync(query.AccountId, ct).ConfigureAwait(false);
            var now = await clock.UtcNowAsync(ct).ConfigureAwait(false);
            IReadOnlyList<SessionItem> items = account is null
                ? []
                : await store.ValidSessionsAsync(SessionValidity.For(account, now), start.Value?.Id, query.Page.Limit + 1, ct).ConfigureAwait(false);
            return TransactionOutcome.Rollback(items);
        }, cancellationToken).ConfigureAwait(false);
        var views = rows.Select(r => new SessionView(r.Id, r.CreatedAt, r.ExpiresAt, r.Id == query.SessionId)).ToList();
        return CursorPaging.ToPage(views, query.Page.Limit, static v => new KeysetPosition(v.CreatedAt, v.Id), cursors, binding);
    }
}

/// <summary><c>getMfaStatus</c> (design G-10, OD-I04-9): MFA is on when the flag or an active authenticator says so.</summary>
public sealed class GetMfaStatusHandler(IMfaStore store, IControlPlaneTransaction transaction) : IQueryHandler<GetMfaStatusQuery, bool>
{
    public async Task<Result<bool>> HandleAsync(GetMfaStatusQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return await transaction.ExecuteAsync(ControlPlaneTransactionOptions.UnscopedRollbackOnly, async ct =>
        {
            var account = await store.FindAccountAsync(query.AccountId, ct).ConfigureAwait(false);
            return TransactionOutcome.Rollback<Result<bool>>(account is not null && await MfaState.IsActiveAsync(store, account, ct).ConfigureAwait(false));
        }, cancellationToken).ConfigureAwait(false);
    }
}
