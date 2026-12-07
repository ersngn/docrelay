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
/// or rolls back a tenant transaction, and its only lifecycle is <see cref="ExecuteAsync{T}"/> (the standalone path of
/// <see cref="TenantTransactionExtensions"/> runs the same lifecycle). One per DI scope; one physical <c>docrelay_app</c>
/// connection and one transaction per execution.
/// <list type="bullet">
/// <item><b>Ownership:</b> the instance is claimed atomically (no nesting, no concurrent owner). A unit of work is
/// joinable: module contexts join it from the owner's async flow (connection + transaction; the scope interceptor
/// applies <c>app.workspace_id</c> transaction-locally on adoption, ADR-013 decision 4) and never commit on their own.
/// A standalone transaction is exclusive: nested tenant transactions are rejected (F02).</item>
/// <item><b>One joined operation at a time:</b> joined operations hold a lease (a top-level lease, and a child lease per
/// operation for nested joins); an overlapping one, for example a second join started by a child task of the owner's
/// flow, or by a child task that outlived the operation which started it, is rejected and disqualifies the transaction.
/// Before the outcome the executor takes the top-level lease itself: an operation still running then (a child task the
/// work did not await) disqualifies the transaction, which is never committed partially. A flow of an ended generation (a
/// delayed child task) can neither join nor start another transaction, EF-native ones included. <b>Programming
/// contract:</b> parallel database operations are not supported; direct commands of an operation's own work that overlap
/// its child operations are not leased, and fail closed only through the provider (Npgsql refuses concurrent use of a
/// connection; the failed command disqualifies the transaction).</item>
/// <item><b>Enlistment</b> is recorded before any context state changes, so a partially enlisted context is always
/// reset, and it counts as joined only once adoption completed. Enlisted contexts run without EF's automatic savepoints
/// (restored afterwards): a failed statement fails the whole transaction. Any enlistment failure disqualifies it.</item>
/// <item><b>Commit</b> only for a commit outcome and only when safe: refused (rollback, exception) when a command or
/// SaveChanges of the transaction failed or was cancelled, or a context failed to join; cancellation is checked one last
/// time; then the commit runs with <see cref="CancellationToken.None"/> (the request token never cancels a started commit,
/// P1-E; the commit bound and the server's transaction limit still end its wait) and is
/// <b>verified</b>: a probe pipelined before COMMIT fails on an aborted transaction, which also covers failures EF
/// interception never sees (a reader failing mid-stream). The commit counts as confirmed the moment the server answered;
/// later cleanup never changes that.</item>
/// <item><b>Outcome (P1-D.2, ADR-015 A4.6):</b> success is reported only when the server confirmed the commit. A failed
/// commit step is classified by <see cref="TransactionOutcomeClassifier"/> from the step, the kind of failure and
/// whether the session survived. "Not committed" is claimed only where the server reported an error and the session
/// survived; a lost session or an unanswered commit is ambiguous (the provider's failure propagates, never a rollback
/// claim) and is never retried here. After a failed commit step the provider's rollback is not called (its answer would
/// prove nothing), except for the aborted-transaction refusal, whose transaction is still open; disposal ends whatever
/// else is still open. Every outcome other than a confirmed commit or rollback is logged once as event 41005, with
/// non-sensitive fields only; a transaction abandoned with work still running on a path that does not commit is
/// reported by event 41003 instead.</item>
/// <item><b>Rollback</b> for a rollback outcome, any exception and any refused commit, with
/// <see cref="CancellationToken.None"/>. A rollback that fails is reported by the outcome event, not as a cleanup
/// failure.</item>
/// <item><b>End, whatever the outcome:</b> the generation stops counting first (its scope markers and failure reports
/// become stale); each context is reset (change tracker cleared, transaction detached, savepoint setting restored, a
/// fresh unopened connection of its own); then the transaction and the connection are disposed. Each step is protected:
/// a failure (any non-fatal exception, including one of the logger) never skips the others, never replaces the original
/// exception and never turns a confirmed commit into an error. It is logged as event 41002 with the step and the
/// exception type only, and a context that could not be reset is marked unusable (the scope interceptor rejects it).</item>
/// </list>
/// </summary>
public sealed partial class TenantUnitOfWork(IServiceProvider services, IWorkspaceScope workspaceScope, ILogger<TenantUnitOfWork>? logger = null)
    : ITenantUnitOfWork
{
    private const string CommitProbeSql = "SELECT 1";
    private const string CommitSql = "COMMIT";

    // Outcomes of a refused commit: each says only what is known, and only about the executor's own transaction.
    private const string Disqualified =
        "The tenant transaction was aborted and its commit refused (a command or SaveChanges failed or was cancelled, a " +
        "context could not join or joined without the ownership token, or an operation of it overlapped or was still " +
        "running when the outcome was decided)";

    private const string AbortedMessage = Disqualified + "; the executor rolled this transaction back and did not commit it (fail closed).";

    private const string RollbackPendingMessage = Disqualified + "; the executor did not commit it. Its rollback is pending: an " +
        "operation of it still uses the connection, and the transaction stays open, uncommitted by the executor, until that " +
        "operation's command or reader ends; only then is the connection released for the provider to roll the transaction " +
        "back (fail closed).";

    private const string RollbackUnconfirmedMessage = Disqualified + "; the executor did not commit it and never sends " +
        "COMMIT for it. Its rollback could not be confirmed (fail closed).";

    private const string OwnershipMessage =
        "This tenant transaction was ended or replaced behind the executor, which did not commit it; the effects of the " +
        "earlier work are unknown (fail closed).";

    private const string JoinedWithoutTokenMessage =
        "The context joined the tenant transaction without storing its ownership token (its scope interceptor does not " +
        "know this executor); the join is refused and the transaction cannot commit (fail closed).";

    internal const string FinishingMessage =
        "The tenant transaction's outcome is being decided: no new command or operation may start in it any more (fail closed).";

    private const string OverlapMessage =
        "Database operations on one tenant transaction never overlap: another operation of this transaction is still running " +
        "(parallel joins are not supported); the transaction is disqualified (fail closed).";

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private readonly AsyncLocal<object?> _flow = new();
    private readonly AsyncLocal<JoinedOperation?> _operation = new();
    private RuntimeDataSource? _dataSource;
    private TenantTransaction? _current;
    private int _claimed;

    /// <summary>Names of the cleanup steps (the <c>Step</c> field of event 41002).</summary>
    internal static class Points
    {
        public const string BatchDispose = "commit batch dispose";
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
    /// The live generation if the calling flow owns it (the owner's flow, or a flow it started), else null: commands and
    /// failure reports of any other flow (a delayed child of an ended generation, a foreign flow) never count for it.
    /// </summary>
    internal TenantTransaction? OwnedByCaller => Current is { } current && ReferenceEquals(_flow.Value, current.Flow) ? current : null;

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

    /// <summary>
    /// Joined work inside the active unit of work: enlist, run, flush, holding the operation lease (top-level, or the
    /// parent operation's child lease for a nested join). Never commits; the owner decides.
    /// </summary>
    internal async Task<TResult> JoinAsync<TResult>(TenantDbContext context, Func<CancellationToken, Task<TResult>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(work);
        var transaction = RequireJoinable();
        // A nested join takes its parent operation's child lease; a join at the owner's level takes the top-level lease. A
        // child task that outlived the operation which started it has no lease to take (overlap: rejected).
        var parent = _operation.Value is { } inherited && ReferenceEquals(inherited.Transaction, transaction) ? inherited : null;
        if (!(parent?.TryEnterChild() ?? transaction.TryEnterTopLevel()))
        {
            transaction.MarkFailed();
            throw new InvalidOperationException(OverlapMessage);
        }

        var operation = new JoinedOperation(transaction);
        try
        {
            _operation.Value = operation; // flows into this operation's work only
            await EnlistAsync(transaction, context, cancellationToken).ConfigureAwait(false);
            var result = await work(cancellationToken).ConfigureAwait(false);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally
        {
            if (operation.Finish()) // a child task it started can no longer use its child lease …
            {
                transaction.MarkFailed(); // … and one still running would overlap whatever comes next
            }

            if (parent is null)
            {
                transaction.ExitTopLevel();
            }
            else
            {
                parent.ExitChild();
            }
        }
    }

    /// <summary>
    /// Rejects a flow that belongs to an ended generation (a delayed child task of an earlier transaction): it must
    /// neither join a later transaction nor start one of its own.
    /// </summary>
    internal void RejectStaleFlow()
    {
        if (_flow.Value is { } flow && Current?.Flow != flow)
        {
            throw new InvalidOperationException(
                "This operation belongs to a tenant transaction that has ended (a delayed child flow); it can neither join nor start a transaction (fail closed).");
        }
    }

    // ---- lifecycle -----------------------------------------------------------------------------------------------------

    private async Task<T> RunAsync<T>(
        bool joinable, Func<TenantTransaction, CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken)
    {
        RejectStaleFlow();
        Claim();
        TenantTransaction? transaction = null;
        try
        {
            var flow = new object();
            transaction = await OpenAsync(joinable, flow, cancellationToken).ConfigureAwait(false);
            _flow.Value = flow; // ownership flows into the work (and nowhere else)
            _operation.Value = null;

            TransactionOutcome<T> outcome;
            try
            {
                outcome = await work(transaction, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Quiesce(transaction);
                await RollbackAsync(transaction).ConfigureAwait(false);
                throw;
            }

            Quiesce(transaction);

            if (outcome.Commits)
            {
                await CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            }
            else if (await RollbackAsync(transaction).ConfigureAwait(false) == TransactionOutcomeClass.OwnershipViolation)
            {
                // The rollback the work asked for could not happen: its transaction was already ended behind the executor.
                throw new InvalidOperationException(OwnershipMessage);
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

    /// <summary>
    /// Before the outcome: closes the command admission (no command of this generation starts any more, even from an
    /// operation that already holds a lease) and takes the top-level lease, keeping it through the end, so no joined
    /// operation can start during commit, rollback or cleanup. If an operation is still running or a command is still in
    /// flight (a child task the work did not await), the work is incomplete: the transaction is disqualified, never
    /// committed partially.
    /// </summary>
    private static void Quiesce(TenantTransaction transaction)
    {
        var busy = transaction.Marker.CloseAdmission(); // commands and SaveChanges calls in progress
        var leased = transaction.TryEnterTopLevel();
        if (busy || !leased)
        {
            // Work of this transaction is still running: its contexts may be in use until it ends (see EndAsync).
            transaction.WorkStillRunning = true;
            transaction.MarkFailed();
        }
    }

    private void Claim()
    {
        if (Interlocked.CompareExchange(ref _claimed, 1, 0) != 0)
        {
            // A nested attempt from the owner's own flow would otherwise lose that work silently: disqualify.
            if (Current is { } active && ReferenceEquals(_flow.Value, active.Flow))
            {
                active.MarkFailed();
            }

            throw new InvalidOperationException(
                "A tenant transaction is already active in this scope; tenant transactions do not nest or run concurrently.");
        }
    }

    private void Release() => Volatile.Write(ref _claimed, 0);

    private async Task<TenantTransaction> OpenAsync(bool joinable, object flow, CancellationToken cancellationToken)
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
            await ProtectedAsync(Points.ConnectionDispose, () => connection.DisposeAsync().AsTask()).ConfigureAwait(false);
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
        RejectStaleFlow();
        var transaction = Current ?? throw new InvalidOperationException("No tenant unit of work is active.");
        if (!transaction.Joinable)
        {
            // A nested attempt from the standalone transaction's own work would otherwise lose that work silently.
            if (ReferenceEquals(_flow.Value, transaction.Flow))
            {
                transaction.MarkFailed();
            }

            throw new InvalidOperationException("Tenant transactions must not be nested.");
        }

        if (!ReferenceEquals(_flow.Value, transaction.Flow))
        {
            throw new InvalidOperationException(
                "The active tenant transaction belongs to another flow of this scope; tenant transactions are never used concurrently.");
        }

        if (transaction.Marker.IsClosed)
        {
            transaction.MarkFailed(); // a nested join of an operation still running while the outcome is decided
            throw new InvalidOperationException(FinishingMessage);
        }

        return transaction;
    }

    private static async Task EnlistAsync(TenantTransaction transaction, TenantDbContext context, CancellationToken cancellationToken)
    {
        try
        {
            if (transaction.Find(context) is { } existing)
            {
                if (existing.Completed)
                {
                    return; // idempotent
                }

                // Its enlistment has not completed (a reentrant join from inside the adoption): never treat it as joined.
                throw new InvalidOperationException("The context is still being enlisted; it cannot be used until its enlistment completed.");
            }

            if (context.IsUnusable)
            {
                throw new InvalidOperationException(TenantDbContext.UnusableMessage);
            }

            if (context.Database.CurrentTransaction is not null)
            {
                throw new InvalidOperationException("The context already has its own transaction; it cannot join the tenant transaction.");
            }

            RejectOwnOpenConnection(context);

            // Recorded (atomically) before any change, so a partially enlisted context is always reset at the end.
            var enlistment = transaction.TryRecord(context, context.Database.AutoSavepointsEnabled)
                ?? throw new InvalidOperationException(OverlapMessage); // another operation enlists it right now
            context.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
            // The executor owns the whole transaction and rolls all of it back on any failure: no per-SaveChanges
            // savepoints, which would keep a failed statement's transaction usable (P1-D §8).
            context.Database.AutoSavepointsEnabled = false;
            await context.Database.UseTransactionAsync(transaction.Transaction, cancellationToken).ConfigureAwait(false);
            if (!transaction.IsOwnershipEstablished && !Mutation.Is("joined-without-token-allowed")) // NEVER MERGE
            {
                // The scope statement of the first join stores the ownership token. A context whose interceptor does not
                // know this executor sends that statement without it. Its work must not run in a transaction whose commit
                // could not be verified, so the join fails here and the transaction is disqualified.
                throw new InvalidOperationException(JoinedWithoutTokenMessage);
            }

            enlistment.Complete();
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
        if (transaction.Failed)
        {
            throw await RefuseAsync(transaction, TransactionOutcomeReport.Phases.BeforeCommit, cause: null).ConfigureAwait(false);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            // P1-E: cancellation applies until the commit starts; a started commit is never cancelled by the request token.
            await RollbackAsync(transaction).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        await VerifiedCommitAsync(transaction).ConfigureAwait(false);
    }

    /// <summary>
    /// The refusal of a disqualified or aborted transaction: rolled back explicitly, reported once with the rollback's
    /// state. Only a confirmed rollback is reported as one.
    /// </summary>
    private async Task<InvalidOperationException> RefuseAsync(TenantTransaction transaction, string phase, Exception? cause)
    {
        var (state, failure) = await TryRollbackAsync(transaction).ConfigureAwait(false);
        switch (state)
        {
            case RollbackState.Confirmed:
                Report(transaction, TransactionOutcomeClass.AbortedRefusal, phase, cause, TransactionOutcomeReport.Rollbacks.Confirmed);
                return new InvalidOperationException(AbortedMessage, cause);
            case RollbackState.Pending:
                Report(transaction, TransactionOutcomeClass.AbortedRefusal, phase, cause, TransactionOutcomeReport.Rollbacks.Pending);
                return new InvalidOperationException(RollbackPendingMessage, cause);
            default:
                var outcome = TransactionOutcomeClassifier.RollbackFailed(
                    failure!, TransactionOutcomeClassifier.IsOpen(transaction.Connection), commitStarted: phase == TransactionOutcomeReport.Phases.CommitExecution);
                Report(transaction, outcome, phase, failure, TransactionOutcomeReport.Rollbacks.Unconfirmed);
                return new InvalidOperationException(
                    outcome == TransactionOutcomeClass.OwnershipViolation ? OwnershipMessage : RollbackUnconfirmedMessage, cause ?? failure);
        }
    }

    /// <summary>
    /// COMMIT in one round trip with a probe pipelined before it. The request token never cancels it; it is confirmed the
    /// moment the batch returns, and disposing the batch is cleanup. Whatever fails here is classified without attributing
    /// the error to a command of the batch (the provider leaves that attribution empty by default):
    /// <list type="bullet">
    /// <item>the probe failing with 25P02 on a surviving session: PostgreSQL aborted the transaction earlier and has
    /// discarded the COMMIT. Refused, with an explicit rollback (the transaction is still open);</item>
    /// <item>any other server error, or the provider's timeout, on a surviving session: not committed;</item>
    /// <item>a lost session, or a FATAL or PANIC error: unknown. The provider's failure propagates unchanged;</item>
    /// <item>the ownership probe failing, or a batch the provider refuses to construct while the connection is open: the
    /// transaction was ended or replaced behind the executor (an ownership violation; the effects of the earlier work
    /// are unknown). A transaction no context adopted sent no statement and carries no token: it commits with the plain
    /// probe. A context that would join without the token is refused at the join and disqualifies the transaction.</item>
    /// </list>
    /// After any of these except the first, the provider's rollback is not called: on a transaction the server already
    /// ended it throws the same refusal as for one ended behind the executor, so it proves nothing. Disposal rolls back
    /// whatever is still open.
    /// </summary>
    private async Task VerifiedCommitAsync(TenantTransaction transaction)
    {
        var connection = transaction.Connection;
        var ownershipProbed = transaction.IsOwnershipEstablished;
        NpgsqlBatch batch;
        try
        {
            var probe = new NpgsqlBatchCommand(ownershipProbed ? TransactionOwnership.ProbeSql : CommitProbeSql);
            if (ownershipProbed)
            {
                probe.Parameters.Add(new NpgsqlParameter { Value = transaction.OwnershipToken });
            }

            batch = new NpgsqlBatch(connection, transaction.Transaction)
            {
                BatchCommands = { probe, new NpgsqlBatchCommand(CommitSql) },
                Timeout = DataSourceLimits.Seconds( // the commit bound
                    (_dataSource ?? throw new InvalidOperationException("No runtime data source.")).Limits.CommitTimeout),
            };
        }
        catch (Exception ex) when (IsCleanupFailure(ex))
        {
            var refused = TransactionOutcomeClassifier.CommitNotConstructed(TransactionOutcomeClassifier.IsOpen(connection));
            Report(transaction, refused, TransactionOutcomeReport.Phases.CommitConstruction, ex);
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
                transaction.Committed = true;
            }
            finally
            {
                await ProtectedAsync(Points.BatchDispose, () => batch.DisposeAsync().AsTask()).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!transaction.Committed && IsCleanupFailure(ex))
        {
            var failed = TransactionOutcomeClassifier.CommitFailed(openBefore, ex, TransactionOutcomeClassifier.IsOpen(connection), ownershipProbed);
            if (failed == TransactionOutcomeClass.AbortedRefusal)
            {
                transaction.MarkFailed(); // the probe found the transaction aborted: PostgreSQL discarded the COMMIT
                throw await RefuseAsync(transaction, TransactionOutcomeReport.Phases.CommitExecution, ex).ConfigureAwait(false);
            }

            Report(transaction, failed, TransactionOutcomeReport.Phases.CommitExecution, ex);
            if (failed == TransactionOutcomeClass.OwnershipViolation)
            {
                throw new InvalidOperationException(OwnershipMessage, ex);
            }

            throw;
        }
    }

    private enum RollbackState
    {
        Confirmed,

        /// <summary>A command or reader of another flow still uses the connection: it is not touched (Npgsql connections
        /// are not thread-safe); the provider rolls the transaction back when that operation releases it (EndAsync).</summary>
        Pending,

        Unconfirmed,
    }

    /// <summary>
    /// The rollback of a rollback outcome, an exception or a cancellation before the commit. It is part of deciding the
    /// outcome, so a failure is reported by the outcome event (the commit was never requested, so nothing was committed by
    /// the executor), never as a cleanup failure, and never rethrown over an exception of the work. The class is returned
    /// so that a rollback outcome is not answered with its value when the rollback showed an ownership violation.
    /// </summary>
    private async Task<TransactionOutcomeClass> RollbackAsync(TenantTransaction transaction)
    {
        var (state, failure) = await TryRollbackAsync(transaction).ConfigureAwait(false);
        if (state != RollbackState.Unconfirmed)
        {
            return TransactionOutcomeClass.ConfirmedRollback; // or pending, which event 41003 reports
        }

        var outcome = TransactionOutcomeClassifier.RollbackFailed(failure!, TransactionOutcomeClassifier.IsOpen(transaction.Connection), commitStarted: false);
        if (!Mutation.Is("refused-rollback-unreported")) // NEVER MERGE
        {
            Report(transaction, outcome, TransactionOutcomeReport.Phases.BeforeCommit, failure, TransactionOutcomeReport.Rollbacks.Unconfirmed);
        }

        return outcome;
    }

    private static async Task<(RollbackState State, Exception? Failure)> TryRollbackAsync(TenantTransaction transaction)
    {
        if (transaction.Marker.Busy)
        {
            return (RollbackState.Pending, null);
        }

        try
        {
            await transaction.Transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return (RollbackState.Confirmed, null);
        }
        catch (Exception ex) when (IsCleanupFailure(ex))
        {
            return (RollbackState.Unconfirmed, ex);
        }
    }

    /// <summary>
    /// Logs the outcome event: the listed non-sensitive fields only, never the exception object or its message. A
    /// failing logger never changes the outcome.
    /// </summary>
    private void Report(TenantTransaction transaction, TransactionOutcomeClass outcome, string phase, Exception? error, string rollback = TransactionOutcomeReport.None)
    {
        var report = TransactionOutcomeReport.Create(outcome, phase, error, TransactionOutcomeClassifier.IsOpen(transaction.Connection), rollback);
        try
        {
            LogOutcome(_logger, report.Level, report.Outcome, report.Phase, report.ErrorType, report.SqlState, report.Severity, report.Session, report.Rollback);
        }
        catch (Exception logFailure) when (IsCleanupFailure(logFailure))
        {
            // There is nowhere left to report it; the outcome stands.
        }
    }

    private async Task EndAsync(TenantTransaction transaction)
    {
        // First: the generation stops counting, so its scope markers and failure reports can never apply again.
        transaction.End();
        Interlocked.CompareExchange(ref _current, null, transaction);

        var enlisted = transaction.TakeEnlisted();
        if (transaction.WorkStillRunning)
        {
            // An operation, SaveChanges or command of another flow may still use these contexts (no command counter proves
            // otherwise): they are neither reset concurrently nor reused. Unusable, they can never join a later transaction,
            // so nothing tracked by that work reaches one.
            foreach (var enlistment in enlisted)
            {
                enlistment.Context.MarkUnusable();
            }

            LogAbandoned(_logger, transaction.Marker.Busy);
        }
        else
        {
            foreach (var enlistment in enlisted)
            {
                await ResetAsync(enlistment).ConfigureAwait(false);
            }
        }

        if (transaction.Marker.Busy)
        {
            // The connection belongs to the command or reader still running: it is released by the thread that ends it,
            // right after it ends (no admission is open any more, so it is the last one). Nothing waits for it here.
            transaction.Marker.WhenDrained(() => ReleaseAfterLastCommand(transaction));
            return;
        }

        await CloseAsync(transaction).ConfigureAwait(false);
    }

    private async Task CloseAsync(TenantTransaction transaction)
    {
        await ProtectedAsync(Points.TransactionDispose, () => transaction.Transaction.DisposeAsync().AsTask()).ConfigureAwait(false);
        // Disposing returns the physical connection to the pool, where Npgsql resets it (DISCARD ALL) before reuse.
        await ProtectedAsync(Points.ConnectionDispose, () => transaction.Connection.DisposeAsync().AsTask()).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs synchronously on the thread whose command (or reader) of an abandoned generation ended last, inside its EF
    /// hook: sequential use of the connection, never concurrent. Closing it closes a reader still open on that thread, and
    /// Npgsql rolls the transaction back when it returns the connection to the pool (a broken connection is discarded).
    /// The provider transaction object is not disposed afterwards: Npgsql reuses it for the next user of the connection.
    /// </summary>
    private void ReleaseAfterLastCommand(TenantTransaction transaction)
    {
        try
        {
            transaction.Connection.Dispose();
        }
        catch (Exception ex) when (IsCleanupFailure(ex))
        {
            try
            {
                LogCleanupFailure(_logger, Points.ConnectionDispose, ex.GetType().Name);
            }
            catch (Exception logFailure) when (IsCleanupFailure(logFailure))
            {
                // Nowhere left to report it; the provider discards a connection it could not reset.
            }
        }
    }

    /// <summary>
    /// Detaches a context from the ended transaction: its change tracker is cleared whatever the outcome (tracked state
    /// may describe rolled-back changes, rows changed by immediate SQL or triggers, or values the database generated),
    /// then it gets a fresh, unopened connection of its own, so a later query in the same DI scope never touches the
    /// disposed shared connection. A context for which any step failed is marked unusable (fail closed).
    /// </summary>
    private async Task ResetAsync(Enlistment enlistment)
    {
        var context = enlistment.Context;
        var reset = await ProtectedAsync(Points.ClearTracker, () =>
        {
            context.ChangeTracker.Clear();
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        reset &= await ProtectedAsync(Points.Detach, () =>
            context.Database.CurrentTransaction is null ? Task.CompletedTask : context.Database.UseTransactionAsync(null)).ConfigureAwait(false);
        reset &= await ProtectedAsync(Points.Savepoints, () =>
        {
            context.Database.AutoSavepointsEnabled = enlistment.AutoSavepoints;
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        reset &= await ProtectedAsync(Points.ConnectionReset, () =>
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
    private async Task<bool> ProtectedAsync(string step, Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (IsCleanupFailure(ex))
        {
            try
            {
                LogCleanupFailure(_logger, step, ex.GetType().Name);
            }
            catch (Exception logFailure) when (IsCleanupFailure(logFailure))
            {
                // A failing logger must not change the outcome either; there is nowhere left to report it.
            }

            return false;
        }
    }

    /// <summary>Every exception during cleanup except a process-fatal one: cleanup must never change the outcome.</summary>
    private static bool IsCleanupFailure(Exception ex) => ex is not OutOfMemoryException;

    [LoggerMessage(EventId = 41003, Level = LogLevel.Warning, Message = "A tenant transaction ended with work still running (an unawaited operation); it was not committed and its contexts are unusable; connection still in use by that work: {ConnectionInUse}")]
    private static partial void LogAbandoned(ILogger logger, bool connectionInUse);

    [LoggerMessage(EventId = 41002, Level = LogLevel.Error, Message = "Tenant transaction cleanup failed ({Step}, {ErrorType}); the outcome stands")]
    private static partial void LogCleanupFailure(ILogger logger, string step, string errorType);

    [LoggerMessage(EventId = 41005, Message = "Tenant transaction outcome: {Outcome} (step: {Phase}; error: {ErrorType}; SQLSTATE: {SqlState}; severity: {Severity}; session: {Session}; rollback: {Rollback})")]
    private static partial void LogOutcome(
        ILogger logger, LogLevel level, TransactionOutcomeClass outcome, string phase, string errorType, string sqlState, string severity, string session, string rollback);
}

/// <summary>Locates the scope's tenant executor from a context (EF's application service provider).</summary>
internal static class TenantUnitOfWorkAccess
{
    public static TenantUnitOfWork? For(TenantDbContext context) =>
        context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider
            ?.GetService(typeof(TenantUnitOfWork)) as TenantUnitOfWork;
}
