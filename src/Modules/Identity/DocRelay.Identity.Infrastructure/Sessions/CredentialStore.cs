using DocRelay.Identity.Application.Sessions;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Identity.Infrastructure.Sessions;

/// <summary>
/// The only reader of <c>identity.users.password_hash</c> (ADR-015 A8.2; owner decision Q3): one parameterized statement
/// (raw-SQL inventory), pinned as the real role. The containment is an application-level guardrail (an architecture
/// allow-list and an integration-suite SQL check); it does not restrict SQL run with compromised database credentials.
/// </summary>
public sealed class CredentialStore(IdentityModuleDbContext db, UserManager<DocRelayUser> users) : ICredentialStore
{
    public string NormalizeEmail(string email) => users.NormalizeEmail(email) ?? throw new ArgumentException("An email address is required.", nameof(email));

    public async Task<StoredCredential?> FindAsync(string normalizedEmail, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(normalizedEmail);
        var rows = await db.Database.SqlQuery<CredentialRow>($"""
            SELECT id AS "AccountId", email_confirmed AS "EmailConfirmed", password_hash AS "PasswordHash",
                   security_stamp AS "SecurityStamp", two_factor_enabled AS "TwoFactorEnabled"
            FROM identity.users WHERE normalized_email = {normalizedEmail}
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows is [var row]
            ? new StoredCredential(row.AccountId, row.EmailConfirmed, row.PasswordHash, row.SecurityStamp ?? "", row.TwoFactorEnabled)
            : null;
    }

    private sealed record CredentialRow(Guid AccountId, bool EmailConfirmed, string? PasswordHash, string? SecurityStamp, bool TwoFactorEnabled)
    {
        public override string ToString() => $"{nameof(CredentialRow)} {{ redacted }}";
    }
}
