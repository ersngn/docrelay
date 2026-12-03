using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Identity.Infrastructure.Verification;

/// <summary>
/// PostgreSQL's <c>clock_timestamp()</c>, truncated to whole milliseconds: the actual time when the statement runs. Not
/// <c>now()</c>, which is the transaction's start time and would be stale after waiting for a row lock (an expired token
/// could pass). A documented raw-SQL exception: EF Core has no translation for it.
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
