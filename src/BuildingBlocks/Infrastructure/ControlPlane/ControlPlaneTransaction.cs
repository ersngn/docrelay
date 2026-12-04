using System.Data.Common;
using DocRelay.BuildingBlocks.Application.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.ControlPlane;

/// <summary>
/// The control-plane transaction executor (ADR-015 Amendment A4; replaces the hand-written unit-of-work calls of
/// I01-T01). One <c>docrelay_control</c> connection and transaction per <see cref="ExecuteAsync{T}"/> call.
/// <list type="bullet">
/// <item><b>Start:</b> the instance is claimed atomically (no nesting, no concurrent use); the connection and transaction
/// open; <c>set_config('app.user_id', …, true)</c> runs for a scoped transaction (the only writer of that setting); every
/// registered control-plane context joins (without EF's automatic savepoints, and only if it has nothing staged).</item>
/// <item><b>Commit:</b> only for a commit outcome: staged EF changes are flushed, cancellation is checked one last time,
/// then the commit runs with <see cref="CancellationToken.None"/> (the request token never cancels a started commit; the
/// provider's command timeout still bounds it, P1-D.1 evidence §11). A commit is
/// refused (rollback, exception) when any command of the transaction failed or was cancelled, even if the work caught
/// the error: PostgreSQL has aborted the transaction and its COMMIT would silently roll back. The guard sees only EF
/// commands, so the commit is also <b>verified</b> (P1-D.1): a probe is pipelined before COMMIT in the same round trip;
/// on an aborted transaction it fails (25P02), PostgreSQL skips the COMMIT and the commit is refused the same way. A
/// commit that itself fails, or loses its connection, is reported as that failure, never as success (its outcome may
/// be ambiguous).</item>
/// <item><b>Rollback:</b> for a rollback outcome, any exception and any cancellation before the commit.</item>
/// <item><b>End, whatever the outcome:</b> each context is detached, its change tracker cleared and given a fresh
/// unopened connection; the transaction and connection are disposed (pooled connections reset with DISCARD ALL). Every
/// cleanup step is protected: a failure of any step (any non-fatal exception) never skips the others, never replaces
/// the original exception and never turns a committed outcome into an error. It is logged without detail (step and
/// exception type), and a context that could not be reset stays unusable (fail closed: the command guard and the
/// enlistment check reject it).</item>
/// </list>
/// Commands outside the active transaction are rejected by <see cref="ControlPlaneCommandGuard"/>.
/// </summary>
public sealed partial class ControlPlaneTransaction(
    ControlPlaneDataSource dataSource, IEnumerable<IControlPlaneContext> contexts, ILogger<ControlPlaneTransaction> logger)
    : IControlPlaneTransaction, IAsyncDisposable
{
    private const string SetUserSql = "SELECT set_config('app.user_id', $1, true)";
    private const string CommitProbeSql = "SELECT 1";
    private const string CommitSql = "COMMIT";

    private const string AbortedMessage =
        "A command of this control-plane transaction failed, so PostgreSQL aborted it; it cannot commit (fail closed).";

    private int _active;
    private bool _commandFailed;
    private NpgsqlConnection? _connection;
    private NpgsqlTransaction? _transaction;
    private Guid? _scopeUser;

    internal DbTransaction? Current => _transaction;

    /// <summary>Called by <see cref="ControlPlaneCommandGuard"/> for a failed or cancelled command.</summary>
    internal void CommandFailed(DbTransaction? transaction)
    {
        if (transaction is not null && ReferenceEquals(transaction, _transaction))
        {
            _commandFailed = true;
        }
    }

    public async Task<T> ExecuteAsync<T>(
        ControlPlaneTransactionOptions options, Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(work);
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
        {
            throw new InvalidOperationException("A control-plane transaction is already active in this scope; transactions do not nest or run concurrently.");
        }

        try
        {
            if (options.UserId is { } user)
            {
                if (_scopeUser is { } previous && previous != user)
                {
                    throw new InvalidOperationException("This scope already acted for another account; the control-plane user never switches.");
                }

                _scopeUser = user;
            }

            return await RunAsync(options.UserId, work, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _active, 0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await RollbackAsync().ConfigureAwait(false);
        await DisposeTransactionAsync().ConfigureAwait(false);
    }

    private async Task<T> RunAsync<T>(Guid? userId, Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken)
    {
        var enlisted = contexts.Select(static c => c.Context).ToList();
        try
        {
            await BeginAsync(userId, cancellationToken).ConfigureAwait(false);
            foreach (var context in enlisted)
            {
                await EnlistAsync(context, cancellationToken).ConfigureAwait(false);
            }

            var outcome = await work(cancellationToken).ConfigureAwait(false);
            if (outcome.Commits)
            {
                foreach (var context in enlisted.Where(static c => c.ChangeTracker.HasChanges()))
                {
                    await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                if (_commandFailed)
                {
                    throw new InvalidOperationException(AbortedMessage);
                }

                // Cancellation applies until the commit starts, also for work that only wrote immediately.
                cancellationToken.ThrowIfCancellationRequested();
                await VerifiedCommitAsync().ConfigureAwait(false); // the request token never cancels a started commit
            }
            else
            {
                await RollbackAsync().ConfigureAwait(false);
            }

            return outcome.Value;
        }
        catch
        {
            await RollbackAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            await EndAsync(enlisted).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// COMMIT in one round trip with a probe pipelined before it (P1-D.1; one round trip, as ADR-015 A4.6 states). On a
    /// transaction PostgreSQL aborted, even through a failure the command guard never saw (a reader failing while its
    /// rows are consumed, a raw command), the probe fails with 25P02 and PostgreSQL skips the COMMIT: refused like a
    /// failed command. Only the probe can raise that state: a COMMIT on an aborted transaction silently rolls back
    /// instead, and after the probe failed PostgreSQL skips it. Npgsql 10.0.4 left the error's batch command null in the
    /// measured case, so the refusal does not require attribution to the probe; excluding an error attributed to the
    /// COMMIT is defensive only. Every other failure (the COMMIT failing at the server, a lost connection) propagates
    /// unchanged. The request token never cancels the commit (the provider's command timeout still applies, P1-D.1
    /// evidence §11); disposing the batch is protected cleanup, so it can neither replace a failure nor turn a confirmed
    /// commit into one.
    /// </summary>
    private async Task VerifiedCommitAsync()
    {
        var commit = new NpgsqlBatchCommand(CommitSql);
        var batch = new NpgsqlBatch(_connection, _transaction) { BatchCommands = { new NpgsqlBatchCommand(CommitProbeSql), commit } };
        try
        {
            await batch.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InFailedSqlTransaction && !ReferenceEquals(error.BatchCommand, commit))
        {
            throw new InvalidOperationException(AbortedMessage, error);
        }
        finally
        {
            try
            {
                await batch.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (IsCleanupFailure(ex))
            {
                LogCleanup("commit batch dispose", ex);
            }
        }
    }

    private async Task BeginAsync(Guid? userId, CancellationToken cancellationToken)
    {
        _commandFailed = false;
        _connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        _transaction = await _connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (userId is { } id)
        {
            await using var set = new NpgsqlCommand(SetUserSql, _connection, _transaction);
            set.Parameters.Add(new NpgsqlParameter { Value = id.ToString("D") });
            await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EnlistAsync(DbContext context, CancellationToken cancellationToken)
    {
        if (context.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("The context already has its own transaction; it cannot join the control-plane transaction.");
        }

        if (context.ChangeTracker.HasChanges())
        {
            // Changes staged outside a transaction would otherwise be flushed under this transaction's user scope.
            throw new InvalidOperationException("The context has changes staged outside a control-plane transaction (fail closed).");
        }

        context.Database.SetDbConnection(_connection, contextOwnsConnection: false);
        await context.Database.UseTransactionAsync(_transaction, cancellationToken).ConfigureAwait(false);
        // The executor owns the transaction and rolls all of it back on any failure: no per-SaveChanges savepoints (they
        // cost two extra round trips per flush and would keep a failed statement's transaction usable).
        context.Database.AutoSavepointsEnabled = false;
    }

    private async Task RollbackAsync()
    {
        if (_transaction is null)
        {
            return;
        }

        try
        {
            await _transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCleanupFailure(ex))
        {
            // Already completed (committed or rolled back), or the connection broke: the server discards an open
            // transaction either way. Logged, never rethrown over the original outcome.
            LogCleanup("rollback", ex);
        }
    }

    private async Task EndAsync(IReadOnlyList<DbContext> enlisted)
    {
        foreach (var context in enlisted)
        {
            try
            {
                context.ChangeTracker.Clear();
                if (context.Database.CurrentTransaction is not null)
                {
                    await context.Database.UseTransactionAsync(null).ConfigureAwait(false);
                }

                // Never keep a reference to the disposed shared connection (the guard rejects any command until the next
                // transaction enlists the context again).
                context.Database.SetDbConnection(dataSource.DataSource.CreateConnection(), contextOwnsConnection: true);
            }
            catch (Exception ex) when (IsCleanupFailure(ex))
            {
                LogCleanup("context reset", ex);
            }
        }

        await DisposeTransactionAsync().ConfigureAwait(false);
    }

    private async Task DisposeTransactionAsync()
    {
        var transaction = _transaction;
        var connection = _connection;
        _transaction = null;
        _connection = null;
        try
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (IsCleanupFailure(ex))
        {
            LogCleanup("transaction dispose", ex);
        }

        try
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (IsCleanupFailure(ex))
        {
            // The physical connection is then broken and never returned to the pool as usable.
            LogCleanup("connection dispose", ex);
        }
    }

    /// <summary>Logs a cleanup failure (step and exception type only). A failing logger never changes the outcome either.</summary>
    private void LogCleanup(string step, Exception ex)
    {
        try
        {
            LogCleanupFailure(logger, step, ex.GetType().Name);
        }
        catch (Exception logFailure) when (IsCleanupFailure(logFailure))
        {
            // There is nowhere left to report it; the outcome stands.
        }
    }

    /// <summary>Every exception during cleanup except a process-fatal one: cleanup must never change the outcome.</summary>
    private static bool IsCleanupFailure(Exception ex) => ex is not OutOfMemoryException;

    [LoggerMessage(EventId = 41001, Level = LogLevel.Error, Message = "Control-plane transaction cleanup failed ({Step}, {ErrorType}); the outcome stands")]
    private static partial void LogCleanupFailure(ILogger logger, string step, string errorType);
}
