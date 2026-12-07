using System.Data.Common;
using System.Runtime.CompilerServices;
using DocRelay.BuildingBlocks.Application.Tenancy;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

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
/// that executor generation's liveness token, so it authorizes commands only while the generation is live (Npgsql reuses the provider
/// transaction object on a pooled connection, which therefore never identifies a transaction by itself); every failed or
/// cancelled command, and every failed or cancelled SaveChanges, of the generation is reported to it, so it refuses to
/// commit; a failed scope application is reported, not rolled back here; and joined work can never commit or roll back
/// the executor's transaction through EF (the executor owns it). EF-native transactions (F02: implicit SaveChanges,
/// <c>BeginTransaction</c>, an adopted external transaction) keep their behaviour: markers end with EF's commit and
/// rollback events, and a failed scope application rolls the transaction back. Contexts the executor marked unusable are
/// rejected.</para>
/// </summary>
public sealed class TenantScopeInterceptor(IWorkspaceScope workspaceScope, Func<TenantUnitOfWork?>? executor = null)
    : DbTransactionInterceptor, IDbCommandInterceptor, IDbConnectionInterceptor, ISaveChangesInterceptor
{
    private const string SetScopeSql = "SELECT set_config('" + TenantSql.WorkspaceSetting + "', $1, true)";

    // The first scope statement of an executor-owned transaction also stores its ownership token (no extra round trip).
    private const string SetScopeAndOwnerSql =
        "SELECT set_config('" + TenantSql.WorkspaceSetting + "', $1, true), set_config('" + TransactionOwnership.Setting + "', $2, true)";

    private static readonly object NativeMarker = new();

    private readonly IWorkspaceScope _workspaceScope = workspaceScope ?? throw new ArgumentNullException(nameof(workspaceScope));
    private readonly ConditionalWeakTable<DbTransaction, object> _scopedTransactions = new();
    private readonly ConditionalWeakTable<DbCommand, ScopeMarker> _admitted = new();
    private readonly ConditionalWeakTable<Microsoft.EntityFrameworkCore.DbContext, ScopeMarker> _saving = new();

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
        executor?.Invoke()?.RejectStaleFlow(); // a delayed child of an ended executor transaction must not open its own
        return result;
    }

    public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        RequireUsable(eventData?.Context);
        RequireScope();
        RejectWhileExecutorActive();
        executor?.Invoke()?.RejectStaleFlow(); // a delayed child of an ended executor transaction must not open its own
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

    // Only the executor ends its transactions: joined work that tries to commit or roll back the shared transaction
    // through EF (Database.CommitTransaction, IDbContextTransaction.Commit, …) is refused and disqualifies it.
    public override InterceptionResult TransactionCommitting(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
    {
        RefuseForeignEnd(transaction);
        return result;
    }

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        RefuseForeignEnd(transaction);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult TransactionRollingBack(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
    {
        RefuseForeignEnd(transaction);
        return result;
    }

    public override ValueTask<InterceptionResult> TransactionRollingBackAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        RefuseForeignEnd(transaction);
        return ValueTask.FromResult(result);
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

    // An admitted executor command ends here (non-query and scalar), or when its reader is disposed (a reader keeps the
    // connection busy until then), or in the failed and cancelled hooks below.
    public int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        EndCommand(command);
        return result;
    }

    public ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        EndCommand(command);
        return ValueTask.FromResult(result);
    }

    public object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        EndCommand(command);
        return result;
    }

    public ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        EndCommand(command);
        return ValueTask.FromResult(result);
    }

    public InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
    {
        EndCommand(command);
        return result;
    }

    // A failed or cancelled command aborts a PostgreSQL transaction (savepoints are off in the executor): the executor
    // must not commit it. Reader, scalar and non-query execution, sync and async, all end here. A reader failing while it
    // is being consumed is not reported by EF; the executor's verified commit covers it.
    void IDbCommandInterceptor.CommandFailed(DbCommand command, CommandErrorEventData eventData)
    {
        ReportFailure(command);
        EndCommand(command);
    }

    Task IDbCommandInterceptor.CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken)
    {
        ReportFailure(command);
        EndCommand(command);
        return Task.CompletedTask;
    }

    void IDbCommandInterceptor.CommandCanceled(DbCommand command, CommandEndEventData eventData)
    {
        ReportFailure(command);
        EndCommand(command);
    }

    Task IDbCommandInterceptor.CommandCanceledAsync(DbCommand command, CommandEndEventData eventData, CancellationToken cancellationToken)
    {
        ReportFailure(command);
        EndCommand(command);
        return Task.CompletedTask;
    }

    // ---- SaveChanges ----------------------------------------------------------------------------

    // A SaveChanges of a context enlisted in the live executor transaction is refused at its start when it does not come
    // from the owner's flow, before EF builds any command.
    // It is also admitted and counted until it ends, so the executor sees a SaveChanges in progress between its commands.
    InterceptionResult<int> ISaveChangesInterceptor.SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        BeginSave(eventData?.Context);
        return result;
    }

    ValueTask<InterceptionResult<int>> ISaveChangesInterceptor.SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken)
    {
        BeginSave(eventData?.Context);
        return ValueTask.FromResult(result);
    }

    int ISaveChangesInterceptor.SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        EndSave(eventData?.Context);
        return result;
    }

    ValueTask<int> ISaveChangesInterceptor.SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken)
    {
        EndSave(eventData?.Context);
        return ValueTask.FromResult(result);
    }

    // A SaveChanges can fail without any failed command (an UPDATE that affected no row: DbUpdateConcurrencyException).
    // Without savepoints, the statements it already executed stay in the transaction, so the failure disqualifies it.
    void ISaveChangesInterceptor.SaveChangesFailed(DbContextErrorEventData eventData)
    {
        ReportFailure(eventData?.Context);
        EndSave(eventData?.Context);
    }

    Task ISaveChangesInterceptor.SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken)
    {
        ReportFailure(eventData?.Context);
        EndSave(eventData?.Context);
        return Task.CompletedTask;
    }

    // A concurrency failure (an UPDATE or DELETE that affected no row) is raised through this hook, not SaveChangesFailed.
    InterceptionResult ISaveChangesInterceptor.ThrowingConcurrencyException(ConcurrencyExceptionEventData eventData, InterceptionResult result)
    {
        ReportFailure(eventData?.Context);
        EndSave(eventData?.Context);
        return result;
    }

    ValueTask<InterceptionResult> ISaveChangesInterceptor.ThrowingConcurrencyExceptionAsync(
        ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken)
    {
        ReportFailure(eventData?.Context);
        EndSave(eventData?.Context);
        return ValueTask.FromResult(result);
    }

    void ISaveChangesInterceptor.SaveChangesCanceled(DbContextEventData eventData)
    {
        ReportFailure(eventData?.Context);
        EndSave(eventData?.Context);
    }

    Task ISaveChangesInterceptor.SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken)
    {
        ReportFailure(eventData?.Context);
        EndSave(eventData?.Context);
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
        // An executor generation's marker authorizes only while the generation is live: an ended generation's marker on a
        // reused provider object is stale. An EF-native marker ends with EF's commit and rollback events.
        if (command.Transaction is not { } transaction
            || !_scopedTransactions.TryGetValue(transaction, out var marker)
            || marker is ScopeMarker { IsLive: false })
        {
            throw new InvalidOperationException(
                "Tenant commands must run inside a workspace-scoped transaction (use ExecuteInTenantTransactionAsync).");
        }

        // An executor transaction's live marker authorizes only its owner's flow (and flows it started): a delayed child
        // of an ended generation, or a foreign flow, is refused here, before the provider executes anything.
        if (marker is ScopeMarker scopeMarker && executor?.Invoke() is { } owner)
        {
            RequireOwnerFlow(owner);

            // Admitted only until the outcome is being decided; counted until it ends, so the executor sees it in flight.
            if (!scopeMarker.TryBeginCommand())
            {
                throw new InvalidOperationException(TenantUnitOfWork.FinishingMessage);
            }

            _admitted.AddOrUpdate(command, scopeMarker);
        }
    }

    // Removed before it is counted down, so a command ends once even if several end hooks fire for it.
    private void EndCommand(DbCommand command)
    {
        if (_admitted.TryGetValue(command, out var marker) && _admitted.Remove(command))
        {
            marker.EndCommand();
        }
    }

    // Only failures of the owning flow count: a refused command of a stale or foreign flow is not this transaction's.
    private void ReportFailure(DbCommand command) => executor?.Invoke()?.OwnedByCaller?.ReportFailure(command.Transaction);

    private void ReportFailure(Microsoft.EntityFrameworkCore.DbContext? context)
    {
        if (context?.Database.CurrentTransaction is { } current)
        {
            executor?.Invoke()?.OwnedByCaller?.ReportFailure(current.GetDbTransaction());
        }
    }

    private void BeginSave(Microsoft.EntityFrameworkCore.DbContext? context)
    {
        if (context?.Database.CurrentTransaction is { } current && executor?.Invoke() is { } owner
            && owner.Current is { } generation && generation.Owns(current.GetDbTransaction()))
        {
            RequireOwnerFlow(owner);
            if (!generation.Marker.TryBeginSave())
            {
                throw new InvalidOperationException(TenantUnitOfWork.FinishingMessage);
            }

            _saving.AddOrUpdate(context, generation.Marker);
        }
    }

    // Removed before it is counted down, so a SaveChanges ends once even if several end hooks fire for it.
    private void EndSave(Microsoft.EntityFrameworkCore.DbContext? context)
    {
        if (context is not null && _saving.TryGetValue(context, out var marker) && _saving.Remove(context))
        {
            marker.EndSave();
        }
    }

    private static void RequireOwnerFlow(TenantUnitOfWork owner)
    {
        owner.RejectStaleFlow();
        if (owner.OwnedByCaller is null)
        {
            throw new InvalidOperationException(
                "This command does not come from the flow that owns the active tenant transaction; it is refused (fail closed).");
        }
    }

    private void RefuseForeignEnd(DbTransaction transaction)
    {
        if (OwnerOf(transaction) is { } owner)
        {
            owner.MarkFailed();
            throw new InvalidOperationException("Only the tenant executor commits or rolls back its transaction; joined work never ends it.");
        }
    }

    /// <summary>The live executor generation that owns <paramref name="transaction"/>, or null for an EF-native one.</summary>
    private TenantTransaction? OwnerOf(DbTransaction transaction) =>
        executor?.Invoke()?.Current is { } current && current.Owns(transaction) ? current : null;

    private void ApplyScope(DbConnection connection, DbTransaction transaction)
    {
        var owner = OwnerOf(transaction);
        var admitted = Admit(owner);
        var establishesOwnership = owner is { IsOwnershipEstablished: false } || (owner is not null && Mutation.Is("token-on-every-adoption"));
        try
        {
            using var command = CreateScopeCommand(connection, transaction, RequireScope(), establishesOwnership ? owner!.OwnershipToken : owner is null && Mutation.Is("token-for-native") ? "0123456789abcdef0123456789abcdef" : null);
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
        finally
        {
            admitted?.EndCommand();
        }

        if (establishesOwnership)
        {
            owner!.IsOwnershipEstablished = true; // only after the statement succeeded
        }

        _scopedTransactions.AddOrUpdate(transaction, (object?)owner?.Marker ?? NativeMarker);
    }

    private async Task ApplyScopeAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        var owner = OwnerOf(transaction);
        var admitted = Admit(owner);
        var establishesOwnership = owner is { IsOwnershipEstablished: false } || (owner is not null && Mutation.Is("token-on-every-adoption"));
        try
        {
            var command = CreateScopeCommand(connection, transaction, RequireScope(), establishesOwnership ? owner!.OwnershipToken : owner is null && Mutation.Is("token-for-native") ? "0123456789abcdef0123456789abcdef" : null);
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
        finally
        {
            admitted?.EndCommand();
        }

        if (establishesOwnership)
        {
            owner!.IsOwnershipEstablished = true; // only after the statement succeeded
        }

        _scopedTransactions.AddOrUpdate(transaction, (object?)owner?.Marker ?? NativeMarker);
    }

    // The scope command of an executor enlistment runs on the shared connection outside EF's command interception: it is
    // admitted (and counted in flight) like any other command of the generation, or refused once the outcome is decided.
    private static ScopeMarker? Admit(TenantTransaction? owner)
    {
        if (owner is null)
        {
            return null;
        }

        if (!owner.Marker.TryBeginCommand())
        {
            owner.MarkFailed();
            throw new InvalidOperationException(TenantUnitOfWork.FinishingMessage);
        }

        return owner.Marker;
    }

    private void Unmark(DbTransaction transaction) => _scopedTransactions.Remove(transaction);

    private static DbCommand CreateScopeCommand(DbConnection connection, DbTransaction transaction, Guid workspaceId, string? ownershipToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
#pragma warning disable CA2100 // one of two constant statements; the workspace id and the token are bind parameters
        command.CommandText = ownershipToken is null ? SetScopeSql : Mutation.Is("session-level-token") ? SetScopeAndOwnerSql.Replace("$2, true", "$2, false", StringComparison.Ordinal) : SetScopeAndOwnerSql;
#pragma warning restore CA2100
        AddParameter(command, workspaceId.ToString("D"));
        if (ownershipToken is not null)
        {
            AddParameter(command, ownershipToken);
        }

        return command;
    }

    private static void AddParameter(DbCommand command, string value)
    {
        var parameter = command.CreateParameter();
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
