using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Application.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.BuildingBlocks.Infrastructure.Cqrs;

/// <summary>
/// Explicit CQRS registration (ADR-014 decision 1 and F04 amendment A1). The behavior order is fixed here,
/// outermost first: authorization → validation → transaction (unit of work) → idempotency → handler. Modules register handlers, authorizers and
/// validators explicitly; there is no assembly scanning.
/// </summary>
public static class CqrsServiceCollectionExtensions
{
    /// <summary>The pipeline order, exposed for architecture/unit tests.</summary>
    public static IReadOnlyList<Type> PipelineOrder { get; } =
    [
        typeof(AuthorizationBehavior<,>),
        typeof(ValidationBehavior<,>),
        typeof(TransactionBehavior<,>),
        typeof(IdempotencyBehavior<,>),
    ];

    public static IServiceCollection AddDocRelayCqrs(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (services.Any(static d => d.ServiceType == typeof(IDispatcher)))
        {
            return services; // composed once per host, whichever module asks first
        }

        services.AddScoped<IDispatcher, Dispatcher>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new IdempotencyOptions());
        services.TryAddSingleton<IIdempotencyStore, UnavailableIdempotencyStore>();
        services.TryAddScoped<ICurrentActor>(static _ => AnonymousActor.Instance);
        services.TryAddScoped<WorkspaceScope>();
        services.TryAddScoped<IWorkspaceScope>(static sp => sp.GetRequiredService<WorkspaceScope>());
        // Fail closed when no tenant persistence is registered (AddDocRelayPersistence replaces it).
        services.TryAddScoped<ITenantUnitOfWork, UnavailableTenantUnitOfWork>();

        foreach (var behavior in PipelineOrder)
        {
            services.AddScoped(typeof(IPipelineBehavior<,>), behavior);
        }

        return services;
    }

    public static IServiceCollection AddCommandHandler<TCommand, TResult, THandler>(this IServiceCollection services)
        where TCommand : ICommand<TResult>
        where THandler : class, ICommandHandler<TCommand, TResult>
    {
        ArgumentNullException.ThrowIfNull(services);
        EnsureSingleHandler(services, typeof(ICommandHandler<TCommand, TResult>));
        services.AddScoped<ICommandHandler<TCommand, TResult>, THandler>();
        return services;
    }

    public static IServiceCollection AddQueryHandler<TQuery, TResult, THandler>(this IServiceCollection services)
        where TQuery : IQuery<TResult>
        where THandler : class, IQueryHandler<TQuery, TResult>
    {
        ArgumentNullException.ThrowIfNull(services);
        EnsureSingleHandler(services, typeof(IQueryHandler<TQuery, TResult>));
        services.AddScoped<IQueryHandler<TQuery, TResult>, THandler>();
        return services;
    }

    /// <summary>Exactly one authorizer per request type; a second registration is rejected at startup.</summary>
    public static IServiceCollection AddRequestAuthorizer<TRequest, TAuthorizer>(this IServiceCollection services)
        where TAuthorizer : class, IRequestAuthorizer<TRequest>
    {
        ArgumentNullException.ThrowIfNull(services);
        EnsureSingleHandler(services, typeof(IRequestAuthorizer<TRequest>));
        services.AddScoped<IRequestAuthorizer<TRequest>, TAuthorizer>();
        return services;
    }

    private static void EnsureSingleHandler(IServiceCollection services, Type serviceType)
    {
        if (services.Any(d => d.ServiceType == serviceType))
        {
            throw new InvalidOperationException($"{serviceType.Name} for {serviceType.GenericTypeArguments[0].Name} is already registered.");
        }
    }
}
