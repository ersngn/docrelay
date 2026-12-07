using DocRelay.BuildingBlocks.Application.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

public static class PersistenceServiceCollectionExtensions
{
    /// <summary>Connection string for the runtime role (<c>ConnectionStrings:DocRelayRuntime</c>; never committed).</summary>
    public const string RuntimeConnectionStringName = "DocRelayRuntime";

    /// <summary>
    /// Registers the per-scope <see cref="WorkspaceScope"/> and the shared runtime data source. The
    /// connection string is read on first use, so hosts start without a database; using persistence
    /// without configuration fails closed.
    /// </summary>
    public static IServiceCollection AddDocRelayPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddScoped<WorkspaceScope>();
        services.TryAddScoped<IWorkspaceScope>(sp => sp.GetRequiredService<WorkspaceScope>());
        services.TryAddScoped<TenantUnitOfWork>();
        services.Replace(ServiceDescriptor.Scoped<Application.Transactions.ITenantUnitOfWork>(sp => sp.GetRequiredService<TenantUnitOfWork>()));
        // The pinned limits with the pool size the host states (the API sizes when a composition states none).
        services.TryAddSingleton(sp => RuntimeDataSource.Create(
            configuration.GetConnectionString(RuntimeConnectionStringName)
            ?? throw new InvalidOperationException($"ConnectionStrings:{RuntimeConnectionStringName} is not configured."),
            DataSourceLimits.Pinned((sp.GetService<HostDatabaseLimits>() ?? HostDatabaseLimits.Api).RuntimePoolSize)));
        return services;
    }

    /// <summary>Registers a module's tenant DbContext on the runtime data source with the tenant interceptor.</summary>
    public static IServiceCollection AddTenantDbContext<TContext>(this IServiceCollection services, string schema)
        where TContext : TenantDbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDbContext<TContext>((sp, options) => options
            .UseModuleNpgsql(sp.GetRequiredService<RuntimeDataSource>().DataSource, schema)
            .AddInterceptors(new TenantScopeInterceptor(sp.GetRequiredService<IWorkspaceScope>(),
                () => sp.GetService<TenantUnitOfWork>())));
        return services;
    }
}
