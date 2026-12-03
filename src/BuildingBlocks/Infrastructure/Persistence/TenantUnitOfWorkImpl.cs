using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The tenant transaction executor (P1-D; ADR-014 F04 amendment A2, ADR-015 §6): the only mechanism that begins, commits
/// or rolls back a tenant transaction. One per DI scope; one physical <c>docrelay_app</c> connection and one transaction
/// per execution. Both entry paths delegate to it: <see cref="TransactionBehavior{TRequest,TResult}"/> through
/// <see cref="ExecuteAsync{T}"/> (explicit outcome), and the standalone
/// <see cref="TenantTransactionExtensions.ExecuteInTenantTransactionAsync{TResult}"/>.
/// <list type="bullet">
/// <item><b>Ownership:</b> the instance is claimed atomically (no nesting, no concurrent owner). A unit of work is
/// joinable: module contexts join it from the owner's async flow (connection + transaction; the scope interceptor
/// applies <c>app.workspace_id</c> transaction-locally on adoption, ADR-013 decision 4) and never commit on their own.
/// A standalone transaction is exclusive: nested tenant transactions are rejected (F02).</item>
/// <item><b>Enlistment</b> is tracked before any context state changes, so a partially enlisted context is always reset.
/// Enlisted contexts run without EF's automatic savepoints (restored afterwards): the executor owns the whole
/// transaction, and a failed statement fails all of it. Any enlistment failure disqualifies the transaction.</item>
/// <item><b>Commit</b> only for a commit outcome and only when safe: refused (rollback, exception) when any command of the
/// transaction failed or was cancelled (reported by the scope interceptor) or a context failed to join; cancellation is
/// checked one last time; then the commit runs with <see cref="CancellationToken.None"/> (a started commit is never
/// abandoned, P1-E) and is <b>verified</b>: a probe pipelined before COMMIT fails on an aborted transaction, which also
/// covers failures EF interception never sees (a reader failing mid-stream). A plain COMMIT cannot tell: PostgreSQL
/// answers it with ROLLBACK and Npgsql reports success. A failing or ambiguous commit is reported, never as success,
/// and never retried.</item>
/// <item><b>Rollback</b> for a rollback outcome, any exception and any refused commit, with
/// <see cref="CancellationToken.None"/>.</item>
/// <item><b>End, whatever the outcome:</b> the generation stops counting first (its scope markers and failure reports
/// become stale); each context is reset (change tracker cleared unless committed, transaction detached, savepoint
/// setting restored, a fresh unopened connection of its own); then the transaction and the connection are disposed. Each
/// step is protected: a failure (any non-fatal exception) never skips the others, never replaces the original exception
/// and never turns a commit into an error. It is logged as event 41002 with the step and the exception type only, and a
/// context that could not be reset is marked unusable (the scope interceptor and enlistment reject it).</item>
/// </list>
/// </summary>
public sealed partial class TenantUnitOfWork(IServiceProvider services, IWorkspaceScope workspaceScope, ILogger<TenantUnitOfWork>? logger = null)
    : ITenantUnitOfWork, IAsyncDisposable
{
    private const string CommitProbeSql = "SELECT 1";
    private const string CommitSql = "COMMIT";

    private const string AbortedMessage =
        "A command of this tenant transaction failed or was cancelled, so PostgreSQL aborted it; it was rolled back, not committed (fail closed).";

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private readonly AsyncLocal<object?> _flow = new();
    private RuntimeDataSource? _dataSource;
    private TenantTransaction? _current;
    private int _claimed;

    /// <summary>Names of the cleanup and enlistment steps (log field and test fault points).</summary>
    internal static class Points
    {
        public const string Enlist = "enlist";
        public const string Rollback = "rollback";
        public const string ClearTracker = "change tracker";
        public const string Detach = "detach";
        public const string Savepoints = "savepoints";
        public const string ConnectionReset = "connection reset";
        public const string TransactionDispose = "transaction dispose";
        public const string ConnectionDispose = "connection dispose";
    }

    public bool IsAvailable => true;

    public bool IsActive => Volatile.Read(ref _current) is not null;

    /// <summary>The live generation, for the scope interceptor (scope markers and failure reports).</summary>
    internal TenantTransaction? Current => Volatile.Read(ref _current);

    /// <summary>
    /// Test-only fault injection (integration tests via InternalsVisibleTo; always null in production): called with the
    /// step name and context before each protected cleanup step and during enlistment; a throwing hook simulates that
    /// step failing.
    /// </summary>
    internal Action<string, DbContext?>? FaultPoint { get; set; }

    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        return RunAsync(joinable: true, (_, ct) => work(ct), cancellationToken);
    }

    /// <summary>The standalone transaction of <see cref="TenantTransactionExtensions"/>: exclusive; commits whenever the
    /// work returns (it has no outcome; unchanged contract), after flushing the context.</summary>
    internal async Task<TResult> ExecuteStandaloneAsync<TResult>(TenantDbContext context, Func<CancellationToken, Task<TResult>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(work);
        RequireScope(); // fail closed for a missing scope first (F02), before anything else is checked or opened
        RejectOwnOpenConnection(context); // before a connection is taken from the pool for the executor
        return await RunAsync(joinable: false, async (transaction, ct) =>
        {
            await EnlistAsync(transaction, context, ct).ConfigureAwait(false);
            var result = await work(ct).ConfigureAwait(false);
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
            return TransactionOutcome.Commit(result);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Joined work inside the active unit of work: enlist, run, flush. Never commits; the owner decides.</summary>
    internal async Task<TResult> JoinAsync<TResult>(TenantDbContext context, Func<CancellationToken, Task<TResult>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(work);
        var transaction = RequireJoinable();
        await EnlistAsync(transaction, context, cancellationToken).ConfigureAwait(false);
        var result = await work(cancellationToken).ConfigureAwait(false);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>Joins <paramref name="context"/> to the active unit of work (idempotent per context).</summary>
    internal Task EnlistAsync(TenantDbContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return EnlistAsync(RequireJoinable(), context, cancellationToken);
    }

    // ---- manual steps: test choreography only (two concurrent units of work); production uses ExecuteAsync ----------

    /// <summary>
    /// Opens a joinable unit of work for test choreography (two concurrent units of work in one test). It has no flow
    /// owner: tests begin it in helper methods whose async context does not flow back. Production code cannot call it
    /// (architecture test) and always runs through <see cref="ExecuteAsync{T}"/> or the standalone path, which enforce
    /// flow ownership.
    /// </summary>
    internal Task BeginAsync(CancellationToken cancellationToken)
    {
        Claim();
        return OpenOrReleaseAsync(cancellationToken);
    }

    /// <summary>Commits the manually begun unit of work with the same rules as <see cref="ExecuteAsync{T}"/>.</summary>
    internal async Task CommitAsync(CancellationToken cancellationToken)
    {
        var transaction = Current ?? throw new InvalidOperationException("No tenant unit of work is active.");
        try
        {
            await CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await EndAsync(transaction).ConfigureAwait(false);
            Release();
        }
    }

    /// <summary>Rolls the manually begun unit of work back (no-op when none is active).</summary>
    internal async Task RollbackAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken; // rollback always runs to completion
        if (Current is not { } transaction)
        {
            return;
        }

        try
        {
            await RollbackAsync(transaction).ConfigureAwait(false);
        }
        finally
        {
            await EndAsync(transaction).ConfigureAwait(false);
            Release();
        }
    }

    public async ValueTask DisposeAsync() => await RollbackAsync(CancellationToken.None).ConfigureAwait(false);

    // ---- lifecycle -----------------------------------------------------------------------------------------------------

    private async Task<T> RunAsync<T>(
        bool joinable, Func<TenantTransaction, CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken)
    {
        Claim();
        TenantTransaction? transaction = null;
        try
        {
            var flow = new object();
            transaction = await OpenAsync(joinable, flow, cancellationToken).ConfigureAwait(false);
            _flow.Value = flow; // ownership flows into the work (and nowhere else)

            TransactionOutcome<T> outcome;
            try
            {
                outcome = await work(transaction, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await RollbackAsync(transaction).ConfigureAwait(false);
                throw;
            }

            if (outcome.Commits)
            {
                await CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await RollbackAsync(transaction).ConfigureAwait(false);
            }

            return outcome.Value;
        }
        finally
        {
            if (transaction is not null)
            {
                await EndAsync(transaction).ConfigureAwait(false);
            }

            Release();
        }
    }

    private void Claim()
    {
        if (Interlocked.CompareExchange(ref _claimed, 1, 0) != 0)
        {
            throw new InvalidOperationException(
                "A tenant transaction is already active in this scope; tenant transactions do not nest or run concurrently.");
        }
    }

    private void Release() => Volatile.Write(ref _claimed, 0);

    private async Task OpenOrReleaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            await OpenAsync(joinable: true, flow: null, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Release();
            throw;
        }
    }

    private async Task<TenantTransaction> OpenAsync(bool joinable, object? flow, CancellationToken cancellationToken)
    {
        RequireScope();

        // Resolved on first use: constructing the executor (or a store depending on it) never touches configuration.
        var dataSource = (RuntimeDataSource)(services.GetService(typeof(RuntimeDataSource))
            ?? throw new InvalidOperationException("No runtime data source is registered."));
        _dataSource = dataSource;
        var connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var npgsqlTransaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var transaction = new TenantTransaction(connection, npgsqlTransaction, joinable, flow);
            Volatile.Write(ref _current, transaction);
            return transaction;
        }
        catch
        {
            await ProtectedAsync(Points.ConnectionDispose, null, () => connection.DisposeAsync().AsTask()).ConfigureAwait(false);
            throw;
        }
    }

    private void RequireScope()
    {
        if (!workspaceScope.HasWorkspace)
        {
            throw new InvalidOperationException("A tenant unit of work requires a verified workspace scope (fail closed).");
        }
    }

    private TenantTransaction RequireJoinable()
    {
        var transaction = Current ?? throw new InvalidOperationException("No tenant unit of work is active.");
        if (!transaction.Joinable)
        {
            throw new InvalidOperationException("Tenant transactions must not be nested.");
        }

        if (transaction.Flow is not null && !ReferenceEquals(_flow.Value, transaction.Flow))
        {
            throw new InvalidOperationException(
                "The active tenant transaction belongs to another flow of this scope; tenant transactions are never used concurrently.");
        }

        return transaction;
    }

    private async Task EnlistAsync(TenantTransaction transaction, TenantDbContext context, CancellationToken cancellationToken)
    {
        if (transaction.IsEnlisted(context))
        {
            return;
        }

        try
        {
            if (context.IsUnusable)
            {
                throw new InvalidOperationException(TenantDbContext.UnusableMessage);
            }

            if (context.Database.CurrentTransaction is not null)
            {
                throw new InvalidOperationException("The context already has its own transaction; it cannot join the tenant transaction.");
            }

            RejectOwnOpenConnection(context);

            // Tracked before any change, so a partially enlisted context is always reset at the end.
            if (!transaction.TryEnlist(context, context.Database.AutoSavepointsEnabled))
            {
                return; // a parallel join of the same context won the race
            }

            context.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
            FaultPoint?.Invoke(Points.Enlist, context);
            // The executor owns the whole transaction and rolls all of it back on any failure: no per-SaveChanges
            // savepoints, which would keep a failed statement's transaction usable (P1-D §8).
            context.Database.AutoSavepointsEnabled = false;
            await context.Database.UseTransactionAsync(transaction.Transaction, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            transaction.MarkFailed();
            throw;
        }
    }

    private static void RejectOwnOpenConnection(TenantDbContext context)
    {
        if (context.Database.GetDbConnection().State != System.Data.ConnectionState.Closed)
        {
            // Its own open connection would be left open (and unscoped) behind the executor's.
            throw new InvalidOperationException("The context holds an open connection of its own; it cannot join the tenant transaction.");
        }
    }

    private async Task CommitAsync(TenantTransaction transaction, CancellationToken cancellationToken)
    {
        try
        {
            if (transaction.Failed)
            {
                throw new InvalidOperationException(AbortedMessage);
            }

            // P1-E: cancellation applies until the commit starts; a started commit is never abandoned.
            cancellationToken.ThrowIfCancellationRequested();
            await VerifiedCommitAsync(transaction).ConfigureAwait(false);
            transaction.Committed = true;
        }
        catch
        {
            await RollbackAsync(transaction).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// COMMIT in one round trip with a probe pipelined before it. On an aborted transaction the probe fails (25P02) and
    /// PostgreSQL skips the COMMIT; on a transaction already ended (behind the executor) Npgsql refuses to execute. The
    /// commit itself is never cancelled.
    /// </summary>
    private static async Task VerifiedCommitAsync(TenantTransaction transaction)
    {
        var batch = new NpgsqlBatch(transaction.Connection, transaction.Transaction)
        {
            BatchCommands = { new NpgsqlBatchCommand(CommitProbeSql), new NpgsqlBatchCommand(CommitSql) },
        };
        await using (batch.ConfigureAwait(false))
        {
            try
            {
                await batch.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InFailedSqlTransaction)
            {
                transaction.MarkFailed();
                throw new InvalidOperationException(AbortedMessage, error);
            }
            catch (PostgresException error) when (ReferenceEquals(error.BatchCommand, batch.BatchCommands[1]))
            {
                transaction.EndedByServer = true; // the COMMIT itself failed: PostgreSQL already ended the transaction
                throw;
            }
        }
    }

    private Task RollbackAsync(TenantTransaction transaction) =>
        transaction.EndedByServer || transaction.Committed
            ? Task.CompletedTask
            : ProtectedAsync(Points.Rollback, null, () => transaction.Transaction.RollbackAsync(CancellationToken.None));

    private async Task EndAsync(TenantTransaction transaction)
    {
        // First: the generation stops counting, so its scope markers and failure reports can never apply again.
        transaction.End();
        Interlocked.CompareExchange(ref _current, null, transaction);

        foreach (var enlistment in transaction.TakeEnlisted())
        {
            await ResetAsync(enlistment, clearTracker: !transaction.Committed).ConfigureAwait(false);
        }

        await ProtectedAsync(Points.TransactionDispose, null, () => transaction.Transaction.DisposeAsync().AsTask()).ConfigureAwait(false);
        // Disposing returns the physical connection to the pool, where Npgsql resets it (DISCARD ALL) before reuse.
        await ProtectedAsync(Points.ConnectionDispose, null, () => transaction.Connection.DisposeAsync().AsTask()).ConfigureAwait(false);
    }

    /// <summary>
    /// Detaches a context from the ended transaction and gives it a fresh, unopened connection of its own, so a later
    /// query in the same DI scope never touches the disposed shared connection. After a rollback the change tracker is
    /// cleared (it describes changes that no longer exist); after a commit it is consistent and kept. A context for which
    /// any step failed is marked unusable (fail closed).
    /// </summary>
    private async Task ResetAsync(Enlistment enlistment, bool clearTracker)
    {
        var context = enlistment.Context;
        var reset = true;
        if (clearTracker)
        {
            reset &= await ProtectedAsync(Points.ClearTracker, context, () =>
            {
                context.ChangeTracker.Clear();
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        reset &= await ProtectedAsync(Points.Detach, context, () =>
            context.Database.CurrentTransaction is null ? Task.CompletedTask : context.Database.UseTransactionAsync(null)).ConfigureAwait(false);
        reset &= await ProtectedAsync(Points.Savepoints, context, () =>
        {
            context.Database.AutoSavepointsEnabled = enlistment.AutoSavepoints;
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        reset &= await ProtectedAsync(Points.ConnectionReset, context, () =>
        {
            context.Database.SetDbConnection(
                (_dataSource ?? throw new InvalidOperationException("No runtime data source.")).DataSource.CreateConnection(),
                contextOwnsConnection: true);
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        if (!reset)
        {
            context.MarkUnusable();
        }
    }

    /// <summary>Runs one cleanup step; a non-fatal failure is logged (step and exception type only) and reported as false.</summary>
    private async Task<bool> ProtectedAsync(string step, DbContext? context, Func<Task> action)
    {
        try
        {
            FaultPoint?.Invoke(step, context);
            await action().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (IsCleanupFailure(ex))
        {
            LogCleanupFailure(_logger, step, ex.GetType().Name);
            return false;
        }
    }

    /// <summary>Every exception during cleanup except a process-fatal one: cleanup must never change the outcome.</summary>
    private static bool IsCleanupFailure(Exception ex) => ex is not OutOfMemoryException;

    [LoggerMessage(EventId = 41002, Level = LogLevel.Error, Message = "Tenant transaction cleanup failed ({Step}, {ErrorType}); the outcome stands")]
    private static partial void LogCleanupFailure(ILogger logger, string step, string errorType);
}

/// <summary>Locates the scope's tenant executor from a context (EF's application service provider).</summary>
internal static class TenantUnitOfWorkAccess
{
    public static TenantUnitOfWork? For(TenantDbContext context) =>
        context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider
            ?.GetService(typeof(TenantUnitOfWork)) as TenantUnitOfWork;
}
