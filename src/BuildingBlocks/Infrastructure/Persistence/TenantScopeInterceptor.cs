using System.Data.Common;
using System.Runtime.CompilerServices;
using DocRelay.BuildingBlocks.Application.Tenancy;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Enforces the scoped-transaction rule of Database Design §02 for one tenant DbContext instance:
/// <list type="bullet">
/// <item>A transaction can only start (or be adopted) when a verified workspace scope exists.</item>
/// <item>On start or adoption, <c>set_config('app.workspace_id', id, true)</c> runs on the same connection and
/// transaction, so the setting is transaction-local and disappears on commit/rollback (no pooled
/// connection can carry it to the next tenant).</item>
/// <item>Every EF command must run inside such a transaction; anything else throws (fail closed),
/// including reads.</item>
/// </list>
/// The workspace id is sent as a bind parameter, never interpolated.
/// <para><b>Tenant executor (P1-D).</b> For a transaction owned by <see cref="TenantUnitOfWork"/>, the scope marker is
/// that executor generation, so it authorizes commands only while the generation is live (Npgsql reuses the provider
/// transaction object on a pooled connection, which therefore never identifies a transaction by itself); every failed or
/// cancelled command of the generation is reported to it, so it refuses to commit; and a failed scope application is
/// reported, not rolled back here (the executor owns the transaction). EF-native transactions (F02: implicit SaveChanges,
/// <c>BeginTransaction</c>, an adopted external transaction) keep their behaviour: markers end with EF's commit and
/// rollback events, and a failed scope application rolls the transaction back. Contexts the executor marked unusable are
/// rejected.</para>
/// </summary>
public sealed class TenantScopeInterceptor(IWorkspaceScope workspaceScope, Func<TenantUnitOfWork?>? executor = null)
    : DbTransactionInterceptor, IDbCommandInterceptor, IDbConnectionInterceptor
{
    private const string SetScopeSql = "SELECT set_config('" + TenantSql.WorkspaceSetting + "', $1, true)";

    private static readonly object NativeMarker = new();

    private readonly IWorkspaceScope _workspaceScope = workspaceScope ?? throw new ArgumentNullException(nameof(workspaceScope));
    private readonly ConditionalWeakTable<DbTransaction, object> _scopedTransactions = new();

    // ---- connections --------------------------------------------------------------------------

    // An unusable context may still reference the ended transaction's disposed connection: refuse before any provider call.
    InterceptionResult IDbConnectionInterceptor.ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        RequireUsable(eventData?.Context);
        return result;
    }

    ValueTask<InterceptionResult> IDbConnectionInterceptor.ConnectionOpeningAsync(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken)
    {
        RequireUsable(eventData?.Context);
        return ValueTask.FromResult(result);
    }

    // ---- transactions -------------------------------------------------------------------------

    public override InterceptionResult<DbTransaction> TransactionStarting(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result)
    {
        RequireUsable(eventData?.Context);
        RequireScope();
        RejectWhileExecutorActive();
        return result;
    }

    public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        RequireUsable(eventData?.Context);
        RequireScope();
        RejectWhileExecutorActive();
        return ValueTask.FromResult(result);
    }

    public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        ApplyScope(connection, result);
        return result;
    }

    public override async ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
    {
        await ApplyScopeAsync(connection, result, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public override DbTransaction TransactionUsed(DbConnection connection, TransactionEventData eventData, DbTransaction result)
    {
        RequireUsable(eventData?.Context);
        ApplyScope(connection, result);
        return result;
    }

    public override async ValueTask<DbTransaction> TransactionUsedAsync(
        DbConnection connection, TransactionEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
    {
        RequireUsable(eventData?.Context);
        await ApplyScopeAsync(connection, result, cancellationToken).ConfigureAwait(false);
        return result;
    }

    // A finished EF-native transaction must never authorize later commands, even if its object were reused.
    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Unmark(transaction);

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Unmark(transaction);
        return Task.CompletedTask;
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => Unmark(transaction);

    public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Unmark(transaction);
        return Task.CompletedTask;
    }

    public override void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) => Unmark(transaction);

    public override Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Unmark(transaction);
        return Task.CompletedTask;
    }

    // ---- commands -----------------------------------------------------------------------------

    public InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        RequireScopedTransaction(command, eventData);
        return result;
    }

    public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        RequireScopedTransaction(command, eventData);
        return ValueTask.FromResult(result);
    }

    public InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        RequireScopedTransaction(command, eventData);
        return result;
    }

    public ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        RequireScopedTransaction(command, eventData);
        return ValueTask.FromResult(result);
    }

    public InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        RequireScopedTransaction(command, eventData);
        return result;
    }

    public ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        RequireScopedTransaction(command, eventData);
        return ValueTask.FromResult(result);
    }

    // A failed or cancelled command aborts a PostgreSQL transaction (savepoints are off in the executor): the executor
    // must not commit it. Reader, scalar and non-query execution, sync and async, all end here. A reader failing while it
    // is being consumed is not reported by EF; the executor's verified commit covers it.
    void IDbCommandInterceptor.CommandFailed(DbCommand command, CommandErrorEventData eventData) => ReportFailure(command);

    Task IDbCommandInterceptor.CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken)
    {
        ReportFailure(command);
        return Task.CompletedTask;
    }

    void IDbCommandInterceptor.CommandCanceled(DbCommand command, CommandEndEventData eventData) => ReportFailure(command);

    Task IDbCommandInterceptor.CommandCanceledAsync(DbCommand command, CommandEndEventData eventData, CancellationToken cancellationToken)
    {
        ReportFailure(command);
        return Task.CompletedTask;
    }

    // ---- helpers ------------------------------------------------------------------------------

    // While the scope's tenant executor is active, contexts must join it (ExecuteInTenantTransactionAsync) rather than
    // start an independent transaction on another connection (ADR-014 F04 amendment A2; review L2).
    private void RejectWhileExecutorActive()
    {
        if (executor?.Invoke()?.IsActive == true)
        {
            throw new InvalidOperationException("A tenant unit of work is active: join it instead of starting an independent transaction.");
        }
    }

    private static void RequireUsable(Microsoft.EntityFrameworkCore.DbContext? context)
    {
        if (context is TenantDbContext { IsUnusable: true })
        {
            throw new InvalidOperationException(TenantDbContext.UnusableMessage);
        }
    }

    private Guid RequireScope() =>
        _workspaceScope.WorkspaceId is { } id && id != Guid.Empty
            ? id
            : throw new InvalidOperationException("Tenant data access requires a verified workspace scope (fail closed).");

    private void RequireScopedTransaction(DbCommand command, CommandEventData eventData)
    {
        RequireUsable(eventData?.Context);
        // An executor generation authorizes only while it is live and only for its own transaction: an ended generation's
        // marker on a reused provider object is stale. An EF-native marker ends with EF's commit and rollback events.
        if (command.Transaction is not { } transaction
            || !_scopedTransactions.TryGetValue(transaction, out var marker)
            || (marker is TenantTransaction generation && !generation.Owns(transaction)))
        {
            throw new InvalidOperationException(
                "Tenant commands must run inside a workspace-scoped transaction (use ExecuteInTenantTransactionAsync).");
        }
    }

    private void ReportFailure(DbCommand command) => executor?.Invoke()?.Current?.ReportFailure(command.Transaction);

    /// <summary>The live executor generation that owns <paramref name="transaction"/>, or null for an EF-native one.</summary>
    private TenantTransaction? OwnerOf(DbTransaction transaction) =>
        executor?.Invoke()?.Current is { } current && current.Owns(transaction) ? current : null;

    private void ApplyScope(DbConnection connection, DbTransaction transaction)
    {
        var owner = OwnerOf(transaction);
        try
        {
            using var command = CreateScopeCommand(connection, transaction, RequireScope());
            command.ExecuteNonQuery();
        }
        catch
        {
            if (owner is not null)
            {
                owner.MarkFailed(); // the executor rolls its transaction back
            }
            else
            {
                // Never leave an unscoped EF-native transaction open on the connection.
                transaction.Rollback();
            }

            throw;
        }

        _scopedTransactions.AddOrUpdate(transaction, (object?)owner ?? NativeMarker);
    }

    private async Task ApplyScopeAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        var owner = OwnerOf(transaction);
        try
        {
            var command = CreateScopeCommand(connection, transaction, RequireScope());
            await using (command.ConfigureAwait(false))
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            if (owner is not null)
            {
                owner.MarkFailed();
            }
            else
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }

        _scopedTransactions.AddOrUpdate(transaction, (object?)owner ?? NativeMarker);
    }

    private void Unmark(DbTransaction transaction) => _scopedTransactions.Remove(transaction);

    private static DbCommand CreateScopeCommand(DbConnection connection, DbTransaction transaction, Guid workspaceId)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
#pragma warning disable CA2100 // constant SQL; the workspace id is a bind parameter
        command.CommandText = SetScopeSql;
#pragma warning restore CA2100
        var parameter = command.CreateParameter();
        parameter.Value = workspaceId.ToString("D");
        command.Parameters.Add(parameter);
        return command;
    }
}
