using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Tenancy;

namespace DocRelay.BuildingBlocks.Application.Transactions;

/// <summary>
/// One tenant transaction on one physical connection for the current DI scope (ADR-014 F04 amendment A2).
/// Module DbContexts and the messaging building block join it; nothing commits until <see cref="CommitAsync"/>.
/// Implemented in BuildingBlocks.Infrastructure; this port has no EF or Npgsql types.
/// </summary>
public interface ITenantUnitOfWork
{
    /// <summary>False when no tenant persistence is configured; eligible commands then fail closed (503).</summary>
    bool IsAvailable { get; }

    bool IsActive { get; }

    Task BeginAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Commits the unit of work. <paramref name="cancellationToken"/> is honoured only until the commit starts (then
    /// everything rolls back); a started commit is never abandoned because of it (P1-E). A failing commit throws and is
    /// never reported as success, even when its outcome is ambiguous.
    /// </summary>
    Task CommitAsync(CancellationToken cancellationToken);

    Task RollbackAsync(CancellationToken cancellationToken);
}

/// <summary>The default when no tenant persistence is registered: never available (fail closed).</summary>
public sealed class UnavailableTenantUnitOfWork : ITenantUnitOfWork
{
    public bool IsAvailable => false;

    public bool IsActive => false;

    public Task BeginAsync(CancellationToken cancellationToken) =>
        throw new InvalidOperationException("No tenant unit of work is available.");

    public Task CommitAsync(CancellationToken cancellationToken) =>
        throw new InvalidOperationException("No tenant unit of work is active.");

    public Task RollbackAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Third pipeline stage (authorization → validation → <b>transaction</b> → idempotency → handler). For a
/// command whose authorization entered a workspace scope, opens the unit of work <b>before</b> idempotency
/// reserves, keeps it through the handler, outbox writes and the receipt, and commits once. Any failure
/// result or exception rolls back everything. Queries and scope-less requests pass through unchanged.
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

        if (!IsCommand || !workspaceScope.HasWorkspace)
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

        await unitOfWork.BeginAsync(cancellationToken).ConfigureAwait(false);
        Result<TResult> result;
        try
        {
            result = await next(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await unitOfWork.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (result.IsSuccess)
        {
            await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await unitOfWork.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return result;
    }
}
