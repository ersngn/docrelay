using Microsoft.EntityFrameworkCore;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

public static class TenantTransactionExtensions
{
    /// <summary>
    /// Runs <paramref name="work"/> in one workspace-scoped transaction on one connection: begin
    /// (interceptor sets <c>app.workspace_id</c> transaction-locally), work, SaveChanges, commit.
    /// Any exception rolls back. <paramref name="cancellationToken"/> applies to the work, SaveChanges and up to the
    /// start of the commit; the commit itself is never abandoned because of it (P1-E). Independent nesting is rejected. When the DI scope has an active
    /// <see cref="TenantUnitOfWork"/>, the context <b>joins</b> it instead (no commit here). Callers must already
    /// have verified membership or grant and entered the <c>WorkspaceScope</c>.
    /// </summary>
    public static async Task<TResult> ExecuteInTenantTransactionAsync<TResult>(
        this TenantDbContext db, Func<CancellationToken, Task<TResult>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(work);

        // Inside the scope's tenant unit of work (ADR-014 F04 amendment A2): join it; the unit of work commits.
        if (TenantUnitOfWorkAccess.ActiveFor(db) is { } unitOfWork)
        {
            await unitOfWork.EnlistAsync(db, cancellationToken).ConfigureAwait(false);
            var joined = await work(cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return joined;
        }

        if (db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("Tenant transactions must not be nested.");
        }

        var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            var result = await work(cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            // P1-E: cancellation applies until the commit starts (disposal then rolls back); a started commit is never
            // abandoned. A failing commit still throws and is never reported as success.
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return result;
        }
    }

    public static Task ExecuteInTenantTransactionAsync(
        this TenantDbContext db, Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        return db.ExecuteInTenantTransactionAsync(async ct =>
        {
            await work(ct).ConfigureAwait(false);
            return true;
        }, cancellationToken);
    }
}
