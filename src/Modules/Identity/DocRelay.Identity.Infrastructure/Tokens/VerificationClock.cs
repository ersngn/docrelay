using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Identity.Infrastructure.Tokens;

/// <summary>
/// The single time authority of persisted verification state (CR-I01-02): token issue time, expiry, consumption and
/// the resend cooldown, and the queued message's <c>expires_at</c> (which the relay compares with the database clock).
/// Read inside the active control-plane transaction, after the row locks it depends on.
/// </summary>
public interface IVerificationClock
{
    /// <summary>The current UTC time, truncated to whole milliseconds (the precision the token state stores).</summary>
    Task<DateTimeOffset> UtcNowAsync(CancellationToken cancellationToken);
}

/// <summary>
/// PostgreSQL's <c>clock_timestamp()</c>: the actual current time when the statement runs. Not <c>now()</c>, which is
/// the transaction's start time and would be stale after waiting for a row lock (an expired token could pass).
/// </summary>
public sealed class DatabaseVerificationClock(IdentityModuleDbContext db) : IVerificationClock
{
    public async Task<DateTimeOffset> UtcNowAsync(CancellationToken cancellationToken)
    {
        var now = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return DateTimeOffset.FromUnixTimeMilliseconds(now.Single().ToUnixTimeMilliseconds());
    }
}
