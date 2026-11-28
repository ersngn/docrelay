using System.Collections.Concurrent;
using DocRelay.BuildingBlocks.Application.Results;

namespace DocRelay.BuildingBlocks.Application.Cqrs;

/// <summary>
/// In-repo dispatcher (ADR-014 decision 1, closes D-08). It resolves exactly one handler and the
/// centrally ordered <see cref="IPipelineBehavior{TRequest,TResult}"/> stages from the current DI scope.
/// Behaviors run in registration order, outermost first. No assembly scanning, no reflection per call
/// beyond a cached closed-generic executor per request type.
/// </summary>
public sealed class Dispatcher(IServiceProvider services) : IDispatcher
{
    private static readonly ConcurrentDictionary<(Type Request, Type Result), object> Executors = new();

    public Task<Result<TResult>> SendAsync<TResult>(ICommand<TResult> command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Executor<TResult>(command.GetType(), typeof(CommandExecutor<,>)).ExecuteAsync(command, services, cancellationToken);
    }

    public Task<Result<TResult>> QueryAsync<TResult>(IQuery<TResult> query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Executor<TResult>(query.GetType(), typeof(QueryExecutor<,>)).ExecuteAsync(query, services, cancellationToken);
    }

    private static RequestExecutor<TResult> Executor<TResult>(Type requestType, Type openExecutor) =>
        (RequestExecutor<TResult>)Executors.GetOrAdd(
            (requestType, typeof(TResult)),
            static (key, open) => Activator.CreateInstance(open.MakeGenericType(key.Request, key.Result))!,
            openExecutor);

    private abstract class RequestExecutor<TResult>
    {
        public abstract Task<Result<TResult>> ExecuteAsync(object request, IServiceProvider services, CancellationToken cancellationToken);

        protected static Task<Result<TResult>> RunPipeline<TRequest>(
            TRequest request, IServiceProvider services, RequestHandlerDelegate<TResult> handler, CancellationToken cancellationToken)
            where TRequest : IRequest<TResult>
        {
            var behaviors = (IEnumerable<IPipelineBehavior<TRequest, TResult>>?)services.GetService(
                typeof(IEnumerable<IPipelineBehavior<TRequest, TResult>>)) ?? [];

            var next = handler;
            foreach (var behavior in behaviors.Reverse())
            {
                var inner = next;
                next = ct => behavior.HandleAsync(request, inner, ct);
            }

            return next(cancellationToken);
        }

        protected static T Required<T>(IServiceProvider services) =>
            (T?)services.GetService(typeof(T))
            ?? throw new InvalidOperationException($"No {typeof(T).Name} is registered for this request; register it explicitly in the module.");
    }

    private sealed class CommandExecutor<TCommand, TResult> : RequestExecutor<TResult>
        where TCommand : ICommand<TResult>
    {
        public override Task<Result<TResult>> ExecuteAsync(object request, IServiceProvider services, CancellationToken cancellationToken)
        {
            var command = (TCommand)request;
            var handler = Required<ICommandHandler<TCommand, TResult>>(services);
            return RunPipeline(command, services, ct => handler.HandleAsync(command, ct), cancellationToken);
        }
    }

    private sealed class QueryExecutor<TQuery, TResult> : RequestExecutor<TResult>
        where TQuery : IQuery<TResult>
    {
        public override Task<Result<TResult>> ExecuteAsync(object request, IServiceProvider services, CancellationToken cancellationToken)
        {
            var query = (TQuery)request;
            var handler = Required<IQueryHandler<TQuery, TResult>>(services);
            return RunPipeline(query, services, ct => handler.HandleAsync(query, ct), cancellationToken);
        }
    }
}
