using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.BuildingBlocks.Infrastructure.ControlPlane;

public static class ControlPlaneServiceCollectionExtensions
{
    /// <summary>Connection string of the control-plane role (<c>ConnectionStrings:DocRelayControl</c>; never committed).</summary>
    public const string ControlConnectionStringName = "DocRelayControl";

    /// <summary>
    /// The control data source (read on first use, so hosts start without a database; use without configuration fails
    /// closed) and the per-scope <see cref="ControlPlaneTransaction"/> executor (<see cref="IControlPlaneTransaction"/>).
    /// </summary>
    public static IServiceCollection AddDocRelayControlPlane(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        // The pinned limits with the pool size the host states (the API sizes when a composition states none).
        services.TryAddSingleton(sp => ControlPlaneDataSource.Create(
            configuration.GetConnectionString(ControlConnectionStringName)
            ?? throw new InvalidOperationException($"ConnectionStrings:{ControlConnectionStringName} is not configured."),
            DataSourceLimits.Pinned((sp.GetService<HostDatabaseLimits>() ?? HostDatabaseLimits.Api).ControlPoolSize)));
        services.TryAddScoped<ControlPlaneTransaction>();
        services.TryAddScoped<IControlPlaneTransaction>(static sp => sp.GetRequiredService<ControlPlaneTransaction>());
        return services;
    }

    /// <summary>
    /// A module's control-plane context: it never opens its own connection (every control-plane transaction enlists it) and every
    /// command must run in the active control-plane transaction.
    /// </summary>
    public static IServiceCollection AddControlPlaneDbContext<TContext>(this IServiceCollection services, string schema)
        where TContext : ModuleDbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDbContext<TContext>((sp, options) => options
            .UseModuleNpgsql(sp.GetRequiredService<ControlPlaneDataSource>().DataSource, schema)
            .AddInterceptors(new ControlPlaneCommandGuard(() => sp.GetRequiredService<ControlPlaneTransaction>())));
        // Every control-plane context joins every control-plane transaction of its scope.
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IControlPlaneContext, ControlPlaneContext<TContext>>());
        return services;
    }
}
