using Microsoft.EntityFrameworkCore;

namespace DocRelay.Automation.Infrastructure.Persistence;

/// <summary>The database time (<c>clock_timestamp()</c>; standards §14), read inside the current tenant transaction and after the caller's locks.</summary>
internal static class AutomationClock
{
    public static Task<DateTimeOffset> NowAsync(AutomationDbContext db, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(cancellationToken);
}
