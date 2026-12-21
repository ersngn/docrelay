using System.Security.Cryptography;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Application.Sessions;
using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Sessions;

/// <summary>
/// Validates the session of the current request against the database (I02, ADR-015 A8.1; no cache): one rollback-only read
/// joining the session and its account, judged entirely by the database clock (<c>now()</c>): not revoked, business
/// audience, before its absolute expiry, active within the idle timeout, account confirmed; then the security-stamp hash
/// is compared in constant time. When <c>last_seen_at</c> is older than the refresh interval, a separate committed update
/// moves it; its failure is logged at Debug and ignored (the session can only expire earlier). A database fault in the
/// read propagates: the request fails (500), it is never treated as anonymous.
/// </summary>
public sealed partial class SessionValidator(
    IdentityModuleDbContext db,
    IControlPlaneTransaction transaction,
    IOptions<SessionOptions> options,
    AccountAdmission admission,
    ILogger<SessionValidator> logger) : ISessionValidator
{
    public async Task<ValidatedSession?> ValidateAsync(string handle, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (SessionStore.HandleHash(handle) is not { } secretHash)
        {
            return null;
        }

        var idleMinutes = options.Value.IdleTimeout.TotalMinutes;
        var refreshMinutes = options.Value.LastSeenRefresh.TotalMinutes;
        var row = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.UnscopedRollbackOnly, async ct =>
            TransactionOutcome.Rollback(await (
                from s in db.Sessions.AsNoTracking()
                join u in db.Users.AsNoTracking() on s.UserId equals u.Id
                where s.SecretHash == secretHash
                      && s.RevokedAt == null
                      && s.Audience == BusinessSession.BusinessAudience
                      && s.ExpiresAt > DateTimeOffset.UtcNow
                      && s.LastSeenAt > DateTimeOffset.UtcNow.AddMinutes(-idleMinutes)
                      && u.EmailConfirmed
                select new SessionRow(s.Id, s.UserId, s.SecurityStampHash, u.SecurityStamp, s.ExpiresAt,
                    s.LastSeenAt < DateTimeOffset.UtcNow.AddMinutes(-refreshMinutes)))
                .SingleOrDefaultAsync(ct).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);

        if (row is null || !CryptographicOperations.FixedTimeEquals(row.StampHash, SessionStore.StampHash(row.CurrentStamp ?? "")))
        {
            return null;
        }

        if (row.RefreshDue)
        {
            // I04-SEC-01 §12 O-2: admitted per account; when refused the best-effort refresh is skipped, never waited for.
            using var lease = admission.TryEnter(AdmissionOperation.Refresh, row.AccountId);
            if (lease is not null)
            {
                await RefreshLastSeenAsync(row.SessionId, idleMinutes, cancellationToken).ConfigureAwait(false);
            }
        }

        return new ValidatedSession(row.SessionId, row.AccountId, row.ExpiresAt);
    }

    private async Task RefreshLastSeenAsync(Guid sessionId, double idleMinutes, CancellationToken cancellationToken)
    {
        try
        {
            await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
                TransactionOutcome.Commit(await db.Sessions
                    .Where(s => s.Id == sessionId && s.RevokedAt == null && s.ExpiresAt > DateTimeOffset.UtcNow
                                && s.LastSeenAt > DateTimeOffset.UtcNow.AddMinutes(-idleMinutes))
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.LastSeenAt, _ => DateTimeOffset.UtcNow), ct).ConfigureAwait(false)),
                cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // the refresh is best effort: failing it can only make the session expire earlier
        catch (Exception error) when (error is not OperationCanceledException)
#pragma warning restore CA1031
        {
            var errorType = error.GetType().Name;
            LogRefreshFailed(logger, errorType);
        }
    }

    private sealed record SessionRow(Guid SessionId, Guid AccountId, byte[] StampHash, string? CurrentStamp, DateTimeOffset ExpiresAt, bool RefreshDue)
    {
        public override string ToString() => $"{nameof(SessionRow)} {{ {SessionId}, redacted }}";
    }

    [LoggerMessage(EventId = 44006, Level = LogLevel.Debug, Message = "Refreshing a session's last activity failed ({ErrorType}); ignored")]
    private static partial void LogRefreshFailed(ILogger logger, string errorType);
}
