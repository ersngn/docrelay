using System.Data.Common;
using System.Runtime.CompilerServices;
using DocRelay.BuildingBlocks.Application.Tenancy;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Enforces the scoped-transaction rule of Database Design §02 for one tenant DbContext instance:
/// <list type="bullet">
/// <item>A transaction can only start (or be adopted) when a verified workspace scope exists.</item>
/// <item>On start, <c>set_config('app.workspace_id', id, true)</c> runs on the same connection and
/// transaction, so the setting is transaction-local and disappears on commit/rollback (no pooled
/// connection can carry it to the next tenant).</item>
/// <item>Every EF command must run inside such a transaction; anything else throws (fail closed),
/// including reads.</item>
/// </list>
/// The workspace id is sent as a bind parameter, never interpolated.
/// </summary>
public sealed class TenantScopeInterceptor(IWorkspaceScope workspaceScope, Func<bool>? unitOfWorkActive = null) : DbTransactionInterceptor, IDbCommandInterceptor
{
    private const string SetScopeSql = "SELECT set_config('" + TenantSql.WorkspaceSetting + "', $1, true)";

    private readonly IWorkspaceScope _workspaceScope = workspaceScope ?? throw new ArgumentNullException(nameof(workspaceScope));
    private readonly ConditionalWeakTable<DbTransaction, object> _scopedTransactions = new();

    // ---- transactions -------------------------------------------------------------------------

    public override InterceptionResult<DbTransaction> TransactionStarting(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result)
    {
        RequireScope();
        RejectWhileUnitOfWorkActive();
        return result;
    }

    public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        RequireScope();
        RejectWhileUnitOfWorkActive();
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
        ApplyScope(connection, result);
        return result;
    }

    public override async ValueTask<DbTransaction> TransactionUsedAsync(
        DbConnection connection, TransactionEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
    {
        await ApplyScopeAsync(connection, result, cancellationToken).ConfigureAwait(false);
        return result;
    }

    // A finished transaction must never authorize later commands, even if its object were reused.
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
        RequireScopedTransaction(command);
        return result;
    }

    public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        RequireScopedTransaction(command);
        return ValueTask.FromResult(result);
    }

    public InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        RequireScopedTransaction(command);
        return result;
    }

    public ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        RequireScopedTransaction(command);
        return ValueTask.FromResult(result);
    }

    public InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        RequireScopedTransaction(command);
        return result;
    }

    public ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        RequireScopedTransaction(command);
        return ValueTask.FromResult(result);
    }

    // ---- helpers ------------------------------------------------------------------------------

    // While the scope's tenant unit of work is active, contexts must join it (ExecuteInTenantTransactionAsync)
    // rather than start an independent transaction on another connection (ADR-014 F04 amendment A2; review L2).
    private void RejectWhileUnitOfWorkActive()
    {
        if (unitOfWorkActive?.Invoke() == true)
        {
            throw new InvalidOperationException("A tenant unit of work is active: join it instead of starting an independent transaction.");
        }
    }

    private Guid RequireScope() =>
        _workspaceScope.WorkspaceId is { } id && id != Guid.Empty
            ? id
            : throw new InvalidOperationException("Tenant data access requires a verified workspace scope (fail closed).");

    private void RequireScopedTransaction(DbCommand command)
    {
        if (command.Transaction is null || !_scopedTransactions.TryGetValue(command.Transaction, out _))
        {
            throw new InvalidOperationException(
                "Tenant commands must run inside a workspace-scoped transaction (use ExecuteInTenantTransactionAsync).");
        }
    }

    private void ApplyScope(DbConnection connection, DbTransaction transaction)
    {
        try
        {
            using var command = CreateScopeCommand(connection, transaction, RequireScope());
            command.ExecuteNonQuery();
        }
        catch
        {
            // Never leave an unscoped transaction open on the connection.
            transaction.Rollback();
            throw;
        }

        _scopedTransactions.AddOrUpdate(transaction, new object());
    }

    private async Task ApplyScopeAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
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
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        _scopedTransactions.AddOrUpdate(transaction, new object());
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
