using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Domain.Verification;
using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Identity.Infrastructure.Verification;

/// <summary>
/// The account's single verification-token row, <c>identity.user_tokens (user_id, 'DocRelay', 'EmailVerification')</c>
/// (owner decision D6, unchanged), on the control role's grants (SELECT/INSERT of the four columns, UPDATE of
/// <c>value</c>, no DELETE).
/// <list type="bullet">
/// <item><b>Read:</b> the one row-lock statement of this store (EF Core has no row-lock operator), materialized as a
/// tracked entity, after the account lock (lock order: account, then token).</item>
/// <item><b>Write:</b> EF change tracking, flushed immediately (an explicit, documented flush: the token write keeps its
/// original position, before the activation UPDATE and before the outbound INSERT). <c>value</c> is the entity's
/// concurrency token, so the UPDATE replaces exactly the state that was read (<c>WHERE … AND value = @original</c>); a
/// first issuance is an INSERT of the four columns, guarded by the primary key. No RETURNING.</item>
/// <item><b>Re-check:</b> before writing, the store re-checks the transition with
/// <see cref="VerificationIssuancePolicy.PermitsTransition"/> under the same locks, for every caller, using its own
/// locked prior state and its own database-clock reading (defense in depth, ADR-015 Amendments A3.2/A4). A refusal
/// writes nothing and returns false; the caller answers it like any other denial.</item>
/// </list>
/// </summary>
public sealed class VerificationTokenStore(IdentityModuleDbContext db, IVerificationClock clock, IssuanceSettings settings) : IVerificationTokenStore
{
    public const string LoginProvider = "DocRelay";
    public const string TokenName = "EmailVerification";

    // Accounts whose token row this store locked, with the transaction that holds the lock: the proof that a later write
    // follows a locked read in the same transaction (a missing tracked row alone proves nothing). EF's transaction id is
    // new for every enlistment; Npgsql reuses its transaction objects on a pooled connection, so they cannot serve.
    private readonly Dictionary<Guid, Guid> _locked = [];

    public async Task<StoredVerificationToken> ReadForUpdateAsync(Guid accountId, CancellationToken cancellationToken)
    {
        var rows = await db.UserTokens.FromSql($"""
            SELECT user_id, login_provider, name, value FROM identity.user_tokens
            WHERE user_id = {accountId} AND login_provider = {LoginProvider} AND name = {TokenName}
            FOR UPDATE
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        _locked[accountId] = ActiveTransaction()
            ?? throw new InvalidOperationException("The verification-token row is read only inside the active transaction.");
        return rows switch
        {
            [] => StoredVerificationToken.Missing,
            [var row] => VerificationTokenStateCodec.Parse(row.Value),
            _ => throw new InvalidOperationException("More than one verification-token row for an account."),
        };
    }

    public async Task<bool> SaveAsync(Guid accountId, StoredVerificationToken read, VerificationTokenState next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(next);

        // Only after this store locked the account's token row in this same transaction (lock order: the caller locked the
        // account first). Then a missing tracked row means "no row under the lock", and the INSERT is still guarded by the
        // primary key.
        if (!_locked.TryGetValue(accountId, out var lockedIn) || ActiveTransaction() is not { } active || lockedIn != active)
        {
            throw new InvalidOperationException("The verification-token row was not read under lock in this transaction.");
        }

        // The prior state is the row this store locked (the change tracker is cleared after every transaction), never the
        // caller's copy.
        var tracked = db.UserTokens.Local.SingleOrDefault(t => t.UserId == accountId && t.LoginProvider == LoginProvider && t.Name == TokenName);
        var prior = tracked is null ? StoredVerificationToken.Missing : VerificationTokenStateCodec.Parse(db.Entry(tracked).Property(t => t.Value).OriginalValue);
        if (prior.Status != read.Status)
        {
            throw new InvalidOperationException("The verification-token state passed does not match the row locked for this account.");
        }

        // The re-check under the locks with this store's own database-clock reading (as the pre-A4 IssueAsync/ConsumeAsync did).
        var now = await clock.UtcNowAsync(cancellationToken).ConfigureAwait(false);
        if (!VerificationIssuancePolicy.PermitsTransition(prior, next, now, settings))
        {
            return false;
        }

        var value = VerificationTokenStateCodec.Format(next);
        if (tracked is null)
        {
            db.UserTokens.Add(new IdentityUserToken<Guid> { UserId = accountId, LoginProvider = LoginProvider, Name = TokenName, Value = value });
        }
        else
        {
            tracked.Value = value;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private Guid? ActiveTransaction() => db.Database.CurrentTransaction?.TransactionId;
}
