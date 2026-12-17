using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.BuildingBlocks.Infrastructure.Admission;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DocRelay.Api;

/// <summary>
/// The API host's admission services (T02 design §10.8; OD-T02-16): one process-local gate and one lookup coalescer, the
/// request-scoped <see cref="IAdmissionContext"/>, and startup feasibility (FEAS-1, -2, -4, -7, -8, C1–C4) that refuses an
/// infeasible configuration. No pool is configured by default and no production value is approved, so the shipped
/// configuration has none and a route whose pool is missing fails closed (503). The approved development configuration
/// (T02-T01 option 2, 1.5 GiB reference container) is <c>appsettings.Development.json</c>, which is never published.
/// </summary>
public static class AdmissionRegistration
{
    public static IServiceCollection AddDocRelayAdmission(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<AdmissionOptions>().Bind(configuration.GetSection(AdmissionOptions.Section)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AdmissionOptions>, AdmissionOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAdmissionShutdownSignal, HostShutdownSignal>();
        services.TryAddSingleton<ResourceAdmissionGate>();
        services.TryAddSingleton<IResourceAdmission>(static sp => sp.GetRequiredService<ResourceAdmissionGate>());
        services.TryAddSingleton<MembershipLookupCoalescer>();
        services.TryAddSingleton<IMembershipLookupCoalescer>(static sp => sp.GetRequiredService<MembershipLookupCoalescer>());
        services.TryAddScoped<IAdmissionContext, AdmissionContext>();
        return services;
    }

    private sealed class HostShutdownSignal(IHostApplicationLifetime lifetime) : IAdmissionShutdownSignal
    {
        public CancellationToken Stopping => lifetime.ApplicationStopping;
    }
}
