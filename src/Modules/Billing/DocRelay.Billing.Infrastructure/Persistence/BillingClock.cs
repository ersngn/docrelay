using Microsoft.EntityFrameworkCore;

namespace DocRelay.Billing.Infrastructure.Persistence;

/// <summary>
/// RS-53: the database time (<c>clock_timestamp()</c>; standards §14), read inside the current tenant transaction of the given
/// context, after the caller's locks. The one clock of the Billing store and the reservation port.
/// </summary>
internal static class BillingClock
{
    public static Task<DateTimeOffset> NowAsync(BillingDbContext db, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(cancellationToken);
}
