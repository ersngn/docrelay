using DocRelay.BuildingBlocks.Application.Results;

namespace DocRelay.BuildingBlocks.Application.Cqrs;

/// <summary>Marker shared by commands and queries; <typeparamref name="TResult"/> is the success value.</summary>
public interface IRequest<TResult>;

/// <summary>A state-changing request (SAD §03). Handlers own their tenant transaction.</summary>
public interface ICommand<TResult> : IRequest<TResult>;

/// <summary>A read-only request. Skips idempotency; still reads inside a scoped tenant transaction.</summary>
public interface IQuery<TResult> : IRequest<TResult>;

/// <summary>
/// Explicit opt-out from the mandatory authorizer (for example sign-in, CSRF bootstrap). Public requests
/// never enter a workspace scope.
/// </summary>
public interface IPublicRequest;

public interface ICommandHandler<in TCommand, TResult>
    where TCommand : ICommand<TResult>
{
    Task<Result<TResult>> HandleAsync(TCommand command, CancellationToken cancellationToken);
}

public interface IQueryHandler<in TQuery, TResult>
    where TQuery : IQuery<TResult>
{
    Task<Result<TResult>> HandleAsync(TQuery query, CancellationToken cancellationToken);
}

/// <summary>The next stage of the pipeline (ultimately the handler).</summary>
public delegate Task<Result<TResult>> RequestHandlerDelegate<TResult>(CancellationToken cancellationToken);

/// <summary>
/// One ordered stage around every request. The order is fixed centrally (ADR-014 decision 1); modules
/// do not add or reorder behaviors.
/// </summary>
public interface IPipelineBehavior<in TRequest, TResult>
    where TRequest : IRequest<TResult>
{
    Task<Result<TResult>> HandleAsync(TRequest request, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken);
}

/// <summary>Sends commands and queries through the ordered pipeline to their single handler.</summary>
public interface IDispatcher
{
    Task<Result<TResult>> SendAsync<TResult>(ICommand<TResult> command, CancellationToken cancellationToken);

    Task<Result<TResult>> QueryAsync<TResult>(IQuery<TResult> query, CancellationToken cancellationToken);
}
