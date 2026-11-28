using Microsoft.EntityFrameworkCore;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

public static class TenantTransactionExtensions
{
    /// <summary>
    /// Runs <paramref name="work"/> in one workspace-scoped transaction on one connection: begin
    /// (interceptor sets <c>app.workspace_id</c> transaction-locally), work, SaveChanges, commit.
    /// Any exception rolls back. Nesting is rejected. Callers must already have verified membership or
    /// grant and entered the <c>WorkspaceScope</c>.
    /// </summary>
    public static async Task<TResult> ExecuteInTenantTransactionAsync<TResult>(
        this TenantDbContext db, Func<CancellationToken, Task<TResult>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(work);

        if (db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("Tenant transactions must not be nested.");
        }

        var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            var result = await work(cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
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
