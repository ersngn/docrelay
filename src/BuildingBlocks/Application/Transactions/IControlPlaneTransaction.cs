namespace DocRelay.BuildingBlocks.Application.Transactions;

/// <summary>
/// Runs work in one control-plane transaction (<c>docrelay_control</c>). The executor owns the connection, the
/// transaction, the transaction-local user scope, the enlistment of the control-plane contexts, flushing their staged
/// changes before commit, commit or rollback, and cleanup. Work never begins, commits or rolls back by itself.
/// <list type="bullet">
/// <item>Commits only for <see cref="TransactionOutcome.Commit{T}"/>; rolls back for a rollback outcome or any exception.</item>
/// <item>Not reentrant: a nested call fails. Sequential transactions in one scope are supported; within one scope the
/// user never switches to a different account.</item>
/// <item>Cancellation applies until the commit starts; the request token never cancels a started commit. The provider's
/// command timeout (Npgsql's default, 30 s, unless the connection string overrides it) still applies to the commit step:
/// Npgsql then tries to cancel the COMMIT and reports a failure whose outcome may be ambiguous; the COMMIT may have been
/// applied (P1-D.1 evidence §11).</item>
/// <item>A database error aborts the PostgreSQL transaction (no savepoints), and a later COMMIT would silently roll back.
/// Work that catches a provider exception therefore never returns a commit outcome. If it does, the commit is refused
/// (an exception, nothing committed): the executor verifies the commit, including after failures it never saw.</item>
/// </list>
/// </summary>
public interface IControlPlaneTransaction
{
    Task<T> ExecuteAsync<T>(
        ControlPlaneTransactionOptions options, Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken);
}
