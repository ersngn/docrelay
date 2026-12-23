using DocRelay.BuildingBlocks.Application.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>Registration of module job types (ADR-016 Amendment A2).</summary>
public static class ModuleJobServiceCollectionExtensions
{
    /// <summary>Declares a module's job type, in every host that schedules or runs it.</summary>
    public static IServiceCollection AddModuleJobType(this IServiceCollection services, ModuleJobType type)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(type);
        services.AddSingleton(new ModuleJobTypeRegistration(type));
        return services;
    }

    /// <summary>Worker only: the handler and the provider call of a declared type with an external step.</summary>
    public static IServiceCollection AddExternalJob<THandler, TExecutor>(this IServiceCollection services, ModuleJobType type)
        where THandler : class, IExternalJobHandler
        where TExecutor : class, IJobExecutor
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(type);
        services.AddScoped<THandler>();
        services.AddScoped<TExecutor>();
        services.AddSingleton(new ModuleJobHandlerRegistration(type, typeof(THandler), typeof(TExecutor)));
        return services;
    }

    /// <summary>Worker only: the handler of a declared database-only type.</summary>
    public static IServiceCollection AddDatabaseJob<THandler>(this IServiceCollection services, ModuleJobType type)
        where THandler : class, IJobTypeHandler
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(type);
        services.AddScoped<IJobTypeHandler, THandler>();
        services.AddSingleton(new ModuleJobHandlerRegistration(type, typeof(THandler), ExecutorType: null));
        return services;
    }

    /// <summary>Worker only: the gate of a lane, and the lane's runner (keyed by the lane).</summary>
    public static IServiceCollection AddJobLaneGate<TGate>(this IServiceCollection services, JobLane lane)
        where TGate : class, IJobLaneGate
    {
        ArgumentNullException.ThrowIfNull(services);
        if (lane == JobLane.Default)
        {
            throw new ArgumentException("The default lane has no gate.", nameof(lane));
        }

        services.AddSingleton<TGate>();
        services.AddSingleton(new JobLaneGateRegistration(lane));
        services.AddKeyedSingleton(lane, (sp, _) => new JobLaneRunner(lane, sp.GetRequiredService<JobOrchestrator>(), sp.GetRequiredService<TGate>(),
            sp.GetRequiredService<JobRuntimeOptions>(), sp.GetService<JobLaneOptions>() ?? new JobLaneOptions(), sp.GetRequiredService<TimeProvider>()));
        return services;
    }
}
