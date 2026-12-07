using System.Data.Common;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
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
/// then the commit runs with <see cref="CancellationToken.None"/>: the request token never cancels a started commit. The
/// wait is bounded by the commit bound and the provider's cancel handling, not by a wall clock. A commit is refused
/// (rollback, exception) when any command of the transaction failed or was cancelled, even if the work caught the
/// error: PostgreSQL has aborted the transaction and its COMMIT would silently roll back. The guard sees only EF
/// commands, so the commit is also <b>verified</b> (P1-D.1): a probe is pipelined before COMMIT in the same round trip;
/// on an aborted transaction it fails (25P02), PostgreSQL discards the COMMIT and the commit is refused the same way.</item>
/// <item><b>Outcome (P1-D.2, ADR-015 A4.6):</b> success is reported only when the server confirmed the commit. A failed
/// commit step is classified by <see cref="TransactionOutcomeClassifier"/> from the step, the kind of failure and
/// whether the session survived. "Not committed" is claimed only where the server reported an error and the session
/// survived; a lost session or an unanswered commit is ambiguous (the provider's failure propagates, never a rollback
/// claim) and is never retried here. After a failed commit step the provider's rollback is not called (its answer would
/// prove nothing), except for the aborted-transaction refusal, whose transaction is still open; disposal ends whatever
/// else is still open. Every outcome other than a confirmed commit or rollback is logged once as event 41004, with
/// non-sensitive fields only.</item>
/// <item><b>Rollback:</b> for a rollback outcome, any exception and any cancellation before the commit. A rollback
/// that fails is reported by the outcome event, not as a cleanup failure.</item>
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
    // The statement a transaction sends when it begins also stores its ownership token (no extra round trip for a
    // user-scoped transaction; one for an unscoped transaction that may commit; none for a rollback-only one).
    internal const string SetUserAndOwnerSql =
        "SELECT set_config('app.user_id', $1, true), set_config('" + TransactionOwnership.Setting + "', $2, true)";

    private const string CommitSql = "COMMIT";

    private const string AbortedMessage =
        "A command of this control-plane transaction failed, so PostgreSQL aborted it; it cannot commit (fail closed).";

    private const string OwnershipMessage =
        "This control-plane transaction was ended or replaced behind the executor, which did not commit it; the effects " +
        "of the earlier work are unknown (fail closed).";

    private const string NoTokenMessage =
        "This control-plane transaction stored no ownership token, so its commit cannot be verified; it is rolled back " +
        "(fail closed).";

    private const string RollbackOnlyMessage =
        "A rollback-only control-plane transaction returned a commit outcome; it is rolled back (fail closed).";

    private int _active;
    private bool _commandFailed;
    private bool _settled; // the outcome was decided (rolled back, or the commit step began): no rollback call afterwards
    private NpgsqlConnection? _connection;
    private NpgsqlTransaction? _transaction;
    private Guid? _scopeUser;
    private string? _ownershipToken; // set once the begin statement stored it on the server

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

            return await RunAsync(options, work, cancellationToken).ConfigureAwait(false);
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

    private async Task<T> RunAsync<T>(
        ControlPlaneTransactionOptions options, Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken)
    {
        var enlisted = contexts.Select(static c => c.Context).ToList();
        try
        {
            await BeginAsync(options, cancellationToken).ConfigureAwait(false);
            foreach (var context in enlisted)
            {
                await EnlistAsync(context, cancellationToken).ConfigureAwait(false);
            }

            var outcome = await work(cancellationToken).ConfigureAwait(false);
            if (outcome.Commits)
            {
                if (!options.CanCommit)
                {
                    throw new InvalidOperationException(RollbackOnlyMessage);
                }

                foreach (var context in enlisted.Where(static c => c.ChangeTracker.HasChanges()))
                {
                    await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                if (_commandFailed)
                {
                    throw await RefuseAsync(TransactionOutcomeReport.Phases.BeforeCommit, cause: null).ConfigureAwait(false);
                }

                // Cancellation applies until the commit starts, also for work that only wrote immediately.
                cancellationToken.ThrowIfCancellationRequested();
                await VerifiedCommitAsync().ConfigureAwait(false); // the request token never cancels a started commit
            }
            else if (await RollbackAsync().ConfigureAwait(false) == TransactionOutcomeClass.OwnershipViolation)
            {
                // The rollback the work asked for could not happen: its transaction was already ended behind the executor.
                throw new InvalidOperationException(OwnershipMessage);
            }

            return outcome.Value;
        }
        catch
        {
            await RollbackAsync().ConfigureAwait(false); // does nothing once the outcome was decided
            throw;
        }
        finally
        {
            await EndAsync(enlisted).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// COMMIT in one round trip with a probe pipelined before it (P1-D.1; one round trip, as ADR-015 A4.6 states). The
    /// request token never cancels it. Whatever fails here is classified without attributing the error to a command of
    /// the batch (the provider leaves that attribution empty by default):
    /// <list type="bullet">
    /// <item>the probe failing with 25P02 on a surviving session: PostgreSQL aborted the transaction earlier and has
    /// discarded the COMMIT. Refused like a failed command, with an explicit rollback (the transaction is still open);</item>
    /// <item>any other server error, or the provider's timeout, on a surviving session: not committed;</item>
    /// <item>a lost session, or a FATAL or PANIC error: unknown. The provider's failure propagates unchanged;</item>
    /// <item>the ownership probe failing, or a batch the provider refuses to construct while the connection is open: the
    /// transaction was ended or replaced behind the executor (an ownership violation; the effects of the earlier work
    /// are unknown).</item>
    /// </list>
    /// After any of these except the first, the provider's rollback is not called: on a transaction the server already
    /// ended it throws the same refusal as for one ended behind the executor, so it proves nothing. Disposal rolls back
    /// whatever is still open. Disposing the batch is protected cleanup: it can neither replace a failure nor turn a
    /// confirmed commit into one.
    /// </summary>
    private async Task VerifiedCommitAsync()
    {
        // Every transaction that may commit stored its token when it began. Without one the commit is refused and rolled
        // back by the caller's failure path, never sent unverified.
        var token = _ownershipToken ?? throw new InvalidOperationException(NoTokenMessage);
        _settled = true;
        var connection = _connection!;
        NpgsqlBatch batch;
        try
        {
            var probe = new NpgsqlBatchCommand(TransactionOwnership.ProbeSql) { Parameters = { new NpgsqlParameter { Value = token } } };

            batch = new NpgsqlBatch(connection, _transaction)
            {
                BatchCommands = { probe, new NpgsqlBatchCommand(CommitSql) },
                Timeout = DataSourceLimits.Seconds(dataSource.Limits.CommitTimeout), // the commit bound
            };
        }
        catch (Exception ex) when (IsCleanupFailure(ex))
        {
            var refused = TransactionOutcomeClassifier.CommitNotConstructed(TransactionOutcomeClassifier.IsOpen(connection));
            Report(refused, TransactionOutcomeReport.Phases.CommitConstruction, ex);
            if (refused == TransactionOutcomeClass.OwnershipViolation)
            {
                throw new InvalidOperationException(OwnershipMessage, ex);
            }

            throw;
        }

        var openBefore = TransactionOutcomeClassifier.IsOpen(connection);
        try
        {
            try
            {
                await batch.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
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
        catch (Exception ex) when (IsCleanupFailure(ex))
        {
            var failed = TransactionOutcomeClassifier.CommitFailed(openBefore, ex, TransactionOutcomeClassifier.IsOpen(connection), ownershipProbed: true);
            if (failed == TransactionOutcomeClass.AbortedRefusal)
            {
                _settled = false; // the aborted transaction is still open: it is rolled back explicitly
                throw await RefuseAsync(TransactionOutcomeReport.Phases.CommitExecution, ex).ConfigureAwait(false);
            }

            Report(failed, TransactionOutcomeReport.Phases.CommitExecution, ex);
            if (failed == TransactionOutcomeClass.OwnershipViolation)
            {
                throw new InvalidOperationException(OwnershipMessage, ex);
            }

            throw;
        }
    }

    /// <summary>The refusal of an aborted transaction: rolled back explicitly, reported once with the rollback's state.</summary>
    private async Task<InvalidOperationException> RefuseAsync(string phase, Exception? cause)
    {
        if (await TryRollbackAsync().ConfigureAwait(false) is not { } failure)
        {
            Report(TransactionOutcomeClass.AbortedRefusal, phase, cause, TransactionOutcomeReport.Rollbacks.Confirmed);
            return new InvalidOperationException(AbortedMessage, cause);
        }

        var outcome = TransactionOutcomeClassifier.RollbackFailed(failure, SessionOpen, commitStarted: phase == TransactionOutcomeReport.Phases.CommitExecution);
        Report(outcome, phase, failure, TransactionOutcomeReport.Rollbacks.Unconfirmed);
        return new InvalidOperationException(outcome == TransactionOutcomeClass.OwnershipViolation ? OwnershipMessage : AbortedMessage, cause ?? failure);
    }

    private async Task BeginAsync(ControlPlaneTransactionOptions options, CancellationToken cancellationToken)
    {
        _commandFailed = false;
        _settled = false;
        _ownershipToken = null;
        _connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        _transaction = await _connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!options.CanCommit)
        {
            return; // rollback-only: no user, no token, no statement
        }

        var token = TransactionOwnership.NewToken();
#pragma warning disable CA2100 // one of two constant statements; the user id and the token are bind parameters
        await using var begin = new NpgsqlCommand(options.UserId is null ? TransactionOwnership.EstablishSql : SetUserAndOwnerSql, _connection, _transaction);
#pragma warning restore CA2100
        if (options.UserId is { } id)
        {
            begin.Parameters.Add(new NpgsqlParameter { Value = id.ToString("D") });
        }

        begin.Parameters.Add(new NpgsqlParameter { Value = token });
        await begin.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _ownershipToken = token;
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

    /// <summary>
    /// The rollback of a rollback outcome, an exception or a cancellation before the commit. It runs at most once and
    /// never after the outcome was decided. It is part of deciding the outcome, so a failure is reported by the outcome
    /// event (the commit was never requested, so nothing was committed by the executor), never as a cleanup failure, and
    /// never rethrown over an exception of the work. The class is returned so that a rollback outcome is not answered
    /// with its value when the rollback showed an ownership violation.
    /// </summary>
    private async Task<TransactionOutcomeClass> RollbackAsync()
    {
        if (await TryRollbackAsync().ConfigureAwait(false) is not { } failure)
        {
            return TransactionOutcomeClass.ConfirmedRollback;
        }

        var outcome = TransactionOutcomeClassifier.RollbackFailed(failure, SessionOpen, commitStarted: false);
        if (!DocRelay.BuildingBlocks.Infrastructure.Persistence.Mutation.Is("refused-rollback-unreported")) // NEVER MERGE
        {
            Report(outcome, TransactionOutcomeReport.Phases.BeforeCommit, failure, TransactionOutcomeReport.Rollbacks.Unconfirmed);
        }

        return outcome;
    }

    /// <summary>Returns the failure of the rollback, or null when it succeeded or there was nothing left to roll back.</summary>
    private async Task<Exception?> TryRollbackAsync()
    {
        if (_transaction is null || _settled)
        {
            return null;
        }

        _settled = true;
        try
        {
            await _transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (IsCleanupFailure(ex))
        {
            return ex;
        }
    }

    private bool SessionOpen => _connection is { } connection && TransactionOutcomeClassifier.IsOpen(connection);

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

    /// <summary>
    /// Logs the outcome event: the listed non-sensitive fields only, never the exception object or its message. A
    /// failing logger never changes the outcome.
    /// </summary>
    private void Report(TransactionOutcomeClass outcome, string phase, Exception? error, string rollback = TransactionOutcomeReport.None)
    {
        var report = TransactionOutcomeReport.Create(outcome, phase, error, SessionOpen, rollback);
        try
        {
            LogOutcome(logger, report.Level, report.Outcome, report.Phase, report.ErrorType, report.SqlState, report.Severity, report.Session, report.Rollback);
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

    [LoggerMessage(EventId = 41004, Message = "Control-plane transaction outcome: {Outcome} (step: {Phase}; error: {ErrorType}; SQLSTATE: {SqlState}; severity: {Severity}; session: {Session}; rollback: {Rollback})")]
    private static partial void LogOutcome(
        ILogger logger, LogLevel level, TransactionOutcomeClass outcome, string phase, string errorType, string sqlState, string severity, string session, string rollback);
}
