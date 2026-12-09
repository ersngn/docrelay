using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;

namespace DocRelay.BuildingBlocks.Application.Transactions;

/// <summary>
/// The tenant transaction executor port (P1-D; ADR-014 F04 amendment A2): one tenant transaction on one physical
/// connection for the current DI scope. Module DbContexts and the messaging building block join it; nothing commits
/// until the work returns a commit outcome. Implemented in BuildingBlocks.Infrastructure; this port has no EF or Npgsql
/// types.
/// </summary>
public interface ITenantUnitOfWork
{
    /// <summary>False when no tenant persistence is configured; eligible commands then fail closed (503).</summary>
    bool IsAvailable { get; }

    bool IsActive { get; }

    /// <summary>
    /// Runs <paramref name="work"/> in one tenant transaction and commits only for
    /// <see cref="TransactionOutcome.Commit{T}"/>; <see cref="TransactionOutcome.Rollback{T}"/> and any exception roll
    /// back (the exception is rethrown). A transaction in which a database command failed or was cancelled is refused
    /// (rolled back, exception), never reported as committed. <paramref name="cancellationToken"/> is honoured until the
    /// commit starts; the request token never cancels a started commit (ADR-015 A4.6). A failing commit throws and is never reported as
    /// success, even when its outcome is ambiguous. If the transaction was ended or replaced behind the executor, the call
    /// fails with an exception that says the effects of the earlier work are unknown; this can also answer a rollback
    /// outcome. Transactions do not nest and an executor is never used concurrently.
    /// </summary>
    Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken);
}

/// <summary>The default when no tenant persistence is registered: never available (fail closed).</summary>
public sealed class UnavailableTenantUnitOfWork : ITenantUnitOfWork
{
    public bool IsAvailable => false;

    public bool IsActive => false;

    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("No tenant unit of work is available.");
}

/// <summary>
/// Third pipeline stage (authorization → validation → <b>transaction</b> → idempotency → handler). For a
/// command whose authorization entered a workspace scope, opens the unit of work <b>before</b> idempotency
/// reserves, keeps it through the handler, outbox writes and the receipt, and commits once, through the executor with an
/// explicit outcome (P1-D). Any failure result or exception rolls back everything. Queries and scope-less requests pass
/// through unchanged.
/// </summary>
public sealed class TransactionBehavior<TRequest, TResult>(ITenantUnitOfWork unitOfWork, IWorkspaceScope workspaceScope)
    : IPipelineBehavior<TRequest, TResult>
    where TRequest : IRequest<TResult>
{
    private static readonly bool IsCommand = typeof(TRequest).GetInterfaces()
        .Any(static i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICommand<>));

    public async Task<Result<TResult>> HandleAsync(TRequest request, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(next);

        // The workspace bootstrap request owns its boundaries (ADR-015 A9, D-21): phase B in its own tenant transaction and
        // phase C only after that commit is verified. It is the only request type this behavior ever skips.
        if (!IsCommand || !workspaceScope.HasWorkspace || request is IWorkspaceBootstrapRequest)
        {
            return await next(cancellationToken).ConfigureAwait(false);
        }

        if (!unitOfWork.IsAvailable)
        {
            return new Error(ErrorCodes.ServiceUnavailable);
        }

        if (unitOfWork.IsActive)
        {
            throw new InvalidOperationException("A tenant unit of work is already active in this scope; commands run in their own scope.");
        }

        // The commit rule of the tenant plane is explicit: a successful Result commits, a failed Result rolls back.
        return await unitOfWork.ExecuteAsync(async ct =>
        {
            var result = await next(ct).ConfigureAwait(false);
            return result.IsSuccess ? TransactionOutcome.Commit(result) : TransactionOutcome.Rollback(result);
        }, cancellationToken).ConfigureAwait(false);
    }
}
