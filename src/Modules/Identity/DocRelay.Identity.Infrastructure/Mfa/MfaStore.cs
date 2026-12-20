using DocRelay.Identity.Application.Mfa;
using DocRelay.Identity.Domain.Mfa;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Sessions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Mfa;

/// <summary>
/// The I04 data of <c>identity</c> (design §5.2), inside the caller's control-plane transaction. Raw SQL (inventory) only
/// for the row locks and the authenticator upsert: RS-56 the account lock (<c>FOR NO KEY UPDATE</c>), RS-57 the challenge
/// lock (<c>FOR UPDATE</c>), RS-58 the conditional upsert. Every state change is a conditional set-based update with a
/// rows-affected check by the caller; inserts are staged and flushed by the executor before the verified commit.
/// </summary>
public sealed class MfaStore(IdentityModuleDbContext db, IOptions<SessionOptions> options, StepUpActions actions) : IMfaStore
{
    public async Task<LockedAccount?> LockAccountAsync(Guid userId, CancellationToken cancellationToken)
    {
        var rows = await db.Database.SqlQuery<AccountRow>($"""
            SELECT id AS "Id", security_stamp AS "SecurityStamp", two_factor_enabled AS "TwoFactorEnabled",
                   email_confirmed AS "EmailConfirmed", normalized_email AS "NormalizedEmail", email AS "Email"
            FROM identity.users WHERE id = {userId}
            FOR NO KEY UPDATE
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows is [var row] ? row.ToAccount() : null;
    }

    public async Task<LockedAccount?> FindAccountAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new LockedAccount(u.Id, u.SecurityStamp ?? "", u.TwoFactorEnabled, u.EmailConfirmed, u.NormalizedEmail ?? "", u.Email ?? ""))
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    public async Task<AuthenticatorState?> FindAuthenticatorAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.MfaAuthenticators.AsNoTracking().Where(a => a.UserId == userId)
            .Select(a => new AuthenticatorState(a.ProtectedSecret, a.LastUsedStep, a.DisabledAt == null))
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    public async Task<bool> AdvanceStepAsync(Guid userId, long step, CancellationToken cancellationToken) =>
        await db.MfaAuthenticators.Where(a => a.UserId == userId && a.DisabledAt == null && a.LastUsedStep < step)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.LastUsedStep, step), cancellationToken).ConfigureAwait(false) == 1;

    public async Task<bool> EnableAuthenticatorAsync(Guid userId, byte[] protectedSecret, long lastUsedStep, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(protectedSecret);
        return await db.Database.ExecuteSqlAsync($"""
            INSERT INTO identity.mfa_authenticators (user_id, protected_secret, last_used_step, enabled_at)
            VALUES ({userId}, {protectedSecret}, {lastUsedStep}, {now})
            ON CONFLICT (user_id) DO UPDATE
               SET protected_secret = EXCLUDED.protected_secret, last_used_step = EXCLUDED.last_used_step,
                   enabled_at = EXCLUDED.enabled_at, disabled_at = NULL
             WHERE identity.mfa_authenticators.disabled_at IS NOT NULL
            """, cancellationToken).ConfigureAwait(false) == 1;
    }

    public async Task DisableAuthenticatorAsync(Guid userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        Require(await db.MfaAuthenticators.Where(a => a.UserId == userId && a.DisabledAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.DisabledAt, now), cancellationToken).ConfigureAwait(false), "authenticator");

    public async Task SetTwoFactorAsync(Guid userId, bool enabled, string newSecurityStamp, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(newSecurityStamp);
        var concurrency = Guid.NewGuid().ToString();
        Require(await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.TwoFactorEnabled, enabled)
            .SetProperty(u => u.SecurityStamp, newSecurityStamp)
            .SetProperty(u => u.ConcurrencyStamp, concurrency), cancellationToken).ConfigureAwait(false), "account");
    }

    public async Task<IReadOnlyList<StoredRecoveryCode>> LiveRecoveryCodesAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.MfaRecoveryCodes.AsNoTracking().Where(c => c.UserId == userId && c.UsedAt == null && c.RevokedAt == null)
            .OrderBy(c => c.Id).Select(c => new StoredRecoveryCode(c.Id, c.CodeHash))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    public async Task<bool> UseRecoveryCodeAsync(Guid codeId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.MfaRecoveryCodes.Where(c => c.Id == codeId && c.UsedAt == null && c.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, now), cancellationToken).ConfigureAwait(false) == 1;

    public async Task RevokeRecoveryCodesAsync(Guid userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.MfaRecoveryCodes.Where(c => c.UserId == userId && c.UsedAt == null && c.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.RevokedAt, now), cancellationToken).ConfigureAwait(false);

    public Task AddRecoveryCodesAsync(Guid userId, IReadOnlyList<string> hashes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        foreach (var hash in hashes)
        {
            db.MfaRecoveryCodes.Add(new MfaRecoveryCodeRow { Id = Guid.CreateVersion7(), UserId = userId, CodeHash = hash });
        }

        return Task.CompletedTask;
    }

    public async Task<SecondFactorBudgetState?> BudgetAsync(Guid userId, SecondFactorKind kind, CancellationToken cancellationToken)
    {
        var factor = Factor(kind);
        return await db.MfaFailureBudgets.AsNoTracking().Where(b => b.UserId == userId && b.Factor == factor)
            .Select(b => new SecondFactorBudgetState(b.WindowStartedAt, b.Failures, b.CooldownUntil))
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveBudgetAsync(Guid userId, SecondFactorKind kind, SecondFactorBudgetState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        var factor = Factor(kind);
        var updated = await db.MfaFailureBudgets.Where(b => b.UserId == userId && b.Factor == factor)
            .ExecuteUpdateAsync(s => s
                .SetProperty(b => b.WindowStartedAt, state.WindowStartedAt)
                .SetProperty(b => b.Failures, state.Failures)
                .SetProperty(b => b.CooldownUntil, state.CooldownUntil), cancellationToken).ConfigureAwait(false);
        if (updated == 0)
        {
            db.MfaFailureBudgets.Add(new MfaFailureBudgetRow
            {
                UserId = userId, Factor = factor, WindowStartedAt = state.WindowStartedAt, Failures = state.Failures, CooldownUntil = state.CooldownUntil,
            });
        }
    }

    public Task AddChallengeAsync(Guid id, Guid userId, byte[] bindingHash, byte[] stampHash, bool rememberMe, Guid? replacedSessionId,
        DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        db.MfaChallenges.Add(new MfaChallengeRow
        {
            Id = id, UserId = userId, BindingHash = bindingHash, StampHash = stampHash, RememberMe = rememberMe,
            ReplacedSessionId = replacedSessionId, ExpiresAt = expiresAt, FailedAttempts = 0,
        });
        return Task.CompletedTask;
    }

    public async Task<(Guid UserId, byte[] BindingHash)?> PeekChallengeAsync(Guid challengeId, CancellationToken cancellationToken)
    {
        var row = await db.MfaChallenges.AsNoTracking().Where(c => c.Id == challengeId)
            .Select(c => new { c.UserId, c.BindingHash }).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null ? null : (row.UserId, row.BindingHash);
    }

    public async Task<ChallengeState?> LockChallengeAsync(Guid challengeId, CancellationToken cancellationToken)
    {
        var rows = await db.Database.SqlQuery<ChallengeRowView>($"""
            SELECT id AS "Id", user_id AS "UserId", binding_hash AS "BindingHash", stamp_hash AS "StampHash", remember_me AS "RememberMe",
                   replaced_session_id AS "ReplacedSessionId", expires_at AS "ExpiresAt", failed_attempts AS "FailedAttempts",
                   consumed_at IS NOT NULL AS "Consumed"
            FROM identity.mfa_challenges WHERE id = {challengeId}
            FOR UPDATE
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows is [var r]
            ? new ChallengeState(r.Id, r.UserId, r.BindingHash, r.StampHash, r.RememberMe, r.ReplacedSessionId, r.ExpiresAt, r.FailedAttempts, r.Consumed)
            : null;
    }

    public async Task FailChallengeAsync(Guid challengeId, CancellationToken cancellationToken) =>
        Require(await db.MfaChallenges.Where(c => c.Id == challengeId && c.ConsumedAt == null && c.FailedAttempts < 5)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.FailedAttempts, c => c.FailedAttempts + 1), cancellationToken).ConfigureAwait(false), "challenge");

    public async Task ConsumeChallengeAsync(Guid challengeId, DateTimeOffset now, CancellationToken cancellationToken) =>
        Require(await db.MfaChallenges.Where(c => c.Id == challengeId && c.ConsumedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsumedAt, now), cancellationToken).ConfigureAwait(false), "challenge");

    public async Task SupersedeSetupsAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.MfaSetups.Where(s => s.SessionId == sessionId && s.ConsumedAt == null && s.SupersededAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.SupersededAt, now), cancellationToken).ConfigureAwait(false);

    public Task AddSetupAsync(Guid id, Guid userId, Guid sessionId, byte[] protectedSecret, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        db.MfaSetups.Add(new MfaSetupRow { Id = id, UserId = userId, SessionId = sessionId, ProtectedSecret = protectedSecret, ExpiresAt = expiresAt });
        return Task.CompletedTask;
    }

    public async Task<SetupState?> FindSetupAsync(Guid setupId, Guid userId, CancellationToken cancellationToken) =>
        await db.MfaSetups.AsNoTracking().Where(s => s.Id == setupId && s.UserId == userId)
            .Select(s => new SetupState(s.Id, s.SessionId, s.ProtectedSecret, s.ExpiresAt, s.ConsumedAt == null && s.SupersededAt == null))
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    public async Task ConsumeSetupAsync(Guid setupId, DateTimeOffset now, CancellationToken cancellationToken) =>
        Require(await db.MfaSetups.Where(s => s.Id == setupId && s.ConsumedAt == null && s.SupersededAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ConsumedAt, now), cancellationToken).ConfigureAwait(false), "setup");

    public async Task SupersedeGrantsAsync(GrantKey key, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        await Grants(key).ExecuteUpdateAsync(s => s.SetProperty(g => g.SupersededAt, now), cancellationToken).ConfigureAwait(false);
    }

    public Task AddGrantAsync(GrantKey key, Guid userId, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        Guard(key);
        db.StepUpGrants.Add(new StepUpGrantRow
        {
            Id = Guid.CreateVersion7(), SessionId = key.SessionId, UserId = userId, Action = key.Action, ResourceId = key.ResourceId, ExpiresAt = expiresAt,
        });
        return Task.CompletedTask;
    }

    public async Task<bool> HasGrantAsync(GrantKey key, SessionValidity validity, CancellationToken cancellationToken) =>
        await LiveGrants(key, validity).AnyAsync(cancellationToken).ConfigureAwait(false);

    public async Task<bool> ConsumeGrantAsync(GrantKey key, SessionValidity validity, CancellationToken cancellationToken) =>
        await LiveGrants(key, validity).ExecuteUpdateAsync(s => s.SetProperty(g => g.ConsumedAt, validity.Now), cancellationToken).ConfigureAwait(false) == 1;

    public async Task<DateTimeOffset?> ValidSessionExpiryAsync(Guid sessionId, SessionValidity validity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(validity);
        var expiries = await ValidSessions(validity).Where(s => s.Id == sessionId).Select(s => s.ExpiresAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return expiries is [var expiry] ? expiry : null;
    }

    public async Task<IReadOnlyList<SessionItem>> ValidSessionsAsync(SessionValidity validity, Guid? before, int take, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(validity);
        var query = ValidSessions(validity);
        if (before is { } last)
        {
            query = query.Where(s => s.Id < last);
        }

        return await query.OrderByDescending(s => s.Id).Take(take).Select(s => new SessionItem(s.Id, s.CreatedAt, s.ExpiresAt))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RevokeOtherSessionsAsync(Guid userId, Guid keepSessionId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Sessions.Where(s => s.UserId == userId && s.Id != keepSessionId && s.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), cancellationToken).ConfigureAwait(false);

    public async Task<bool> RevokeOwnSessionAsync(Guid sessionId, SessionValidity validity, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(validity);
        return await ValidSessions(validity).Where(s => s.Id == sessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// The §5.7 validity predicate: the user's own business session, not revoked, before its absolute expiry and within the
    /// idle timeout (database time read after the locks), created under the account's current security stamp.
    /// </summary>
    private IQueryable<BusinessSession> ValidSessions(SessionValidity validity)
    {
        var idleFloor = validity.Now - options.Value.IdleTimeout;
        var stampHash = validity.StampHash;
        return db.Sessions.Where(s => s.UserId == validity.UserId && s.RevokedAt == null && s.Audience == BusinessSession.BusinessAudience
                                      && s.ExpiresAt > validity.Now && s.LastSeenAt > idleFloor && s.SecurityStampHash == stampHash);
    }

    /// <summary>Unconsumed, unsuperseded grants of exactly this key (exact resource match; never a wildcard).</summary>
    private IQueryable<StepUpGrantRow> Grants(GrantKey key)
    {
        Guard(key);
        var query = db.StepUpGrants.Where(g => g.SessionId == key.SessionId && g.Action == key.Action && g.ConsumedAt == null && g.SupersededAt == null);
        return key.ResourceId is { } resource ? query.Where(g => g.ResourceId == resource) : query.Where(g => g.ResourceId == null);
    }

    private IQueryable<StepUpGrantRow> LiveGrants(GrantKey key, SessionValidity validity)
    {
        ArgumentNullException.ThrowIfNull(validity);
        var sessions = ValidSessions(validity).Where(s => s.Id == key.SessionId);
        return Grants(key).Where(g => g.UserId == validity.UserId && g.ExpiresAt > validity.Now && sessions.Any());
    }

    /// <summary>A resource-scoped action needs its resource and a resource-free one must have none — before any data access.</summary>
    private void Guard(GrantKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var rule = actions.Find(key.Action) ?? throw new ArgumentException("Unknown step-up action.", nameof(key));
        if (!StepUpActions.ResourceAllowed(rule, key.ResourceId))
        {
            throw new ArgumentException("The step-up resource does not match the action's rule.", nameof(key));
        }
    }

    private static string Factor(SecondFactorKind kind) => kind switch
    {
        SecondFactorKind.Totp => MfaFailureBudgetRow.Totp,
        SecondFactorKind.Recovery => MfaFailureBudgetRow.Recovery,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static void Require(int rows, string what)
    {
        if (rows != 1)
        {
            throw new InvalidOperationException($"The {what} changed under the account lock.");
        }
    }

    private sealed record AccountRow(Guid Id, string? SecurityStamp, bool TwoFactorEnabled, bool EmailConfirmed, string? NormalizedEmail, string? Email)
    {
        public LockedAccount ToAccount() => new(Id, SecurityStamp ?? "", TwoFactorEnabled, EmailConfirmed, NormalizedEmail ?? "", Email ?? "");

        public override string ToString() => $"{nameof(AccountRow)} {{ {Id}, redacted }}";
    }

    private sealed record ChallengeRowView(
        Guid Id, Guid UserId, byte[] BindingHash, byte[] StampHash, bool RememberMe, Guid? ReplacedSessionId, DateTimeOffset ExpiresAt,
        int FailedAttempts, bool Consumed)
    {
        public override string ToString() => $"{nameof(ChallengeRowView)} {{ {Id}, redacted }}";
    }
}
