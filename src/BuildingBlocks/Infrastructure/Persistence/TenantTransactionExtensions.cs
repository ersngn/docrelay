namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

public static class TenantTransactionExtensions
{
    /// <summary>
    /// Runs <paramref name="work"/> in the workspace-scoped tenant transaction of the scope's executor
    /// (<see cref="TenantUnitOfWork"/>, P1-D), then flushes the context's staged changes.
    /// <list type="bullet">
    /// <item>Inside an active unit of work (the pipeline's <c>TransactionBehavior</c>): the context <b>joins</b> it, from
    /// the owner's flow only; the unit of work alone decides the outcome (nothing commits here).</item>
    /// <item>Otherwise: a standalone transaction on the same executor, which commits whenever the work returns (whatever
    /// value it returns) and rolls back on any exception. Nested tenant transactions are rejected.</item>
    /// </list>
    /// <paramref name="cancellationToken"/> applies to the work, the flush and up to the start of the commit; the request
    /// token never cancels a started commit (ADR-015 A4.6). A transaction in which a command failed or was cancelled is never reported as
    /// committed. Callers must already have verified membership or grant and entered the <c>WorkspaceScope</c>.
    /// </summary>
    public static async Task<TResult> ExecuteInTenantTransactionAsync<TResult>(
        this TenantDbContext db, Func<CancellationToken, Task<TResult>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(work);

        var executor = TenantUnitOfWorkAccess.For(db)
            ?? throw new InvalidOperationException("Tenant persistence is not configured for this context (fail closed).");
        if (executor.IsActive)
        {
            return await executor.JoinAsync(db, work, cancellationToken).ConfigureAwait(false);
        }

        if (db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("Tenant transactions must not be nested.");
        }

        return await executor.ExecuteStandaloneAsync(db, work, cancellationToken).ConfigureAwait(false);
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
