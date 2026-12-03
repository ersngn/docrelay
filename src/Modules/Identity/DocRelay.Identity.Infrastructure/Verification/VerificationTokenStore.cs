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
/// <item><b>Re-check:</b> before writing, the store re-checks the transition against
/// <see cref="VerificationIssuancePolicy.PermitsTransition"/> under the same locks, for every caller (defense in depth,
/// ADR-015 Amendment A4). A refusal is an invariant violation: it throws and the transaction rolls back.</item>
/// </list>
/// </summary>
public sealed class VerificationTokenStore(IdentityModuleDbContext db, IssuanceSettings settings) : IVerificationTokenStore
{
    public const string LoginProvider = "DocRelay";
    public const string TokenName = "EmailVerification";

    public async Task<StoredVerificationToken> ReadForUpdateAsync(Guid accountId, CancellationToken cancellationToken)
    {
        var rows = await db.UserTokens.FromSql($"""
            SELECT user_id, login_provider, name, value FROM identity.user_tokens
            WHERE user_id = {accountId} AND login_provider = {LoginProvider} AND name = {TokenName}
            FOR UPDATE
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            [] => StoredVerificationToken.Missing,
            [var row] => VerificationTokenStateCodec.Parse(row.Value),
            _ => throw new InvalidOperationException("More than one verification-token row for an account."),
        };
    }

    public async Task SaveAsync(Guid accountId, StoredVerificationToken read, VerificationTokenState next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(next);
        if (!VerificationIssuancePolicy.PermitsTransition(read, next, settings))
        {
            throw new InvalidOperationException("The verification-token transition is refused by the issuance policy (fail closed).");
        }

        var value = VerificationTokenStateCodec.Format(next);
        switch (read.Status)
        {
            case StoredTokenStatus.Missing:
                db.UserTokens.Add(new IdentityUserToken<Guid> { UserId = accountId, LoginProvider = LoginProvider, Name = TokenName, Value = value });
                break;
            case StoredTokenStatus.Readable:
                var tracked = db.UserTokens.Local.SingleOrDefault(t => t.UserId == accountId && t.LoginProvider == LoginProvider && t.Name == TokenName)
                    ?? throw new InvalidOperationException("The verification-token row was not read under lock in this transaction.");
                tracked.Value = value;
                break;
            default:
                throw new InvalidOperationException("An unreadable verification-token state is never replaced.");
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
