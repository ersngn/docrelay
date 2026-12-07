namespace DocRelay.BuildingBlocks.Application.Transactions;

/// <summary>
/// Runs work in one control-plane transaction (<c>docrelay_control</c>). The executor owns the connection, the
/// transaction, the transaction-local user scope, the enlistment of the control-plane contexts, flushing their staged
/// changes before commit, commit or rollback, and cleanup. Work never begins, commits or rolls back by itself.
/// <list type="bullet">
/// <item>Commits only for <see cref="TransactionOutcome.Commit{T}"/>; rolls back for a rollback outcome or any exception.</item>
/// <item>Not reentrant: a nested call fails. Sequential transactions in one scope are supported; within one scope the
/// user never switches to a different account.</item>
/// <item>Cancellation applies until the commit starts; the request token never cancels a started commit. The commit step
/// is bounded by the data source's commit bound: when it expires, the provider tries to cancel the COMMIT and reports a
/// failure whose outcome may be ambiguous; the COMMIT may have been applied (ADR-015 A4.6).</item>
/// <item>A database error aborts the PostgreSQL transaction (no savepoints), and a later COMMIT would silently roll back.
/// Work that catches a provider exception therefore never returns a commit outcome. If it does, the commit is refused
/// (an exception, nothing committed): the executor verifies the commit, including after failures it never saw.</item>
/// <item>The commit is verified against the transaction the executor began. If that transaction was ended or replaced
/// behind the executor, the call fails with an exception that says the effects of the earlier work are unknown; this
/// can also answer a rollback outcome. A rollback-only transaction
/// (<see cref="ControlPlaneTransactionOptions.UnscopedRollbackOnly"/>) refuses a commit outcome.</item>
/// </list>
/// </summary>
public interface IControlPlaneTransaction
{
    Task<T> ExecuteAsync<T>(
        ControlPlaneTransactionOptions options, Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken);
}
