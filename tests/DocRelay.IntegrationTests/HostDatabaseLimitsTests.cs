using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Api;
using DocRelay.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DocRelay.IntegrationTests;

/// <summary>
/// P1-D.2 (TC-01, per-host part; the configuration half of TC-11): every effective setting of the data sources the two
/// hosts actually build, resolved from each host's real service registration. No database is needed: a data source
/// connects lazily. The connection strings try to weaken every pinned value.
/// </summary>
public sealed class HostDatabaseLimitsTests
{
    private const string CarriedOptions = "-c statement_timeout=0";

    private const string Overriding =
        "Host=design-time.invalid;Database=unit;Username=unit;Pooling=false;Enlist=true;No Reset On Close=true;Multiplexing=true;" +
        "Include Error Detail=true;Log Parameters=true;Command Timeout=0;Cancellation Timeout=0;Timeout=0;Minimum Pool Size=7;" +
        "Maximum Pool Size=77;Options=" + CarriedOptions;

    private static readonly string[] DevelopmentArgs = ["--environment", Environments.Development];

    private static Dictionary<string, string?> ConnectionStrings() => new()
    {
        [$"ConnectionStrings:{PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}"] = Overriding,
        [$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = Overriding,
        [$"ConnectionStrings:{JobRuntimeServiceCollectionExtensions.SchedulerConnectionStringName}"] = Overriding,
    };

    /// <summary>Every forced setting of one data source: the five safety flags, the three client limits, the startup
    /// options after anything the connection string carried, the pool sizes, and the limits the executor reads.</summary>
    private static void AssertEffective(string name, NpgsqlDataSource source, DataSourceLimits actual, int poolSize)
    {
        var expected = DataSourceLimits.Pinned(poolSize);
        var settings = new NpgsqlConnectionStringBuilder(source.ConnectionString);
        Assert.True(expected == actual, $"{name}: limits {actual}");
        Assert.False(settings.Enlist, $"{name}: Enlist");
        Assert.False(settings.NoResetOnClose, $"{name}: NoResetOnClose");
        Assert.False(settings.Multiplexing, $"{name}: Multiplexing");
        Assert.False(settings.IncludeErrorDetail, $"{name}: IncludeErrorDetail");
        Assert.False(settings.LogParameters, $"{name}: LogParameters");
        Assert.True(settings.CommandTimeout == 20, $"{name}: CommandTimeout {settings.CommandTimeout}");
        Assert.True(settings.CancellationTimeout == 2000, $"{name}: CancellationTimeout {settings.CancellationTimeout}");
        Assert.True(settings.Timeout == 5, $"{name}: Timeout {settings.Timeout}");
        Assert.True(settings.Pooling, $"{name}: Pooling");
        Assert.True(settings.MinPoolSize == 0, $"{name}: MinPoolSize {settings.MinPoolSize}");
        Assert.True(settings.MaxPoolSize == poolSize, $"{name}: MaxPoolSize {settings.MaxPoolSize}");
        Assert.True(
            settings.Options == CarriedOptions + " -c statement_timeout=15000 -c idle_in_transaction_session_timeout=30000 -c transaction_timeout=60000",
            $"{name}: Options '{settings.Options}'");
    }

    [Fact]
    public void The_worker_host_builds_its_three_data_sources_with_the_pinned_limits_and_its_own_pool_sizes()
    {
        var builder = WorkerHost.CreateBuilder(DevelopmentArgs);
        builder.Configuration.AddInMemoryCollection(ConnectionStrings());
        using var host = builder.Build();

        AssertEffective("runtime", host.Services.GetRequiredService<RuntimeDataSource>().DataSource, host.Services.GetRequiredService<RuntimeDataSource>().Limits, 4);
        AssertEffective("control", host.Services.GetRequiredService<ControlPlaneDataSource>().DataSource, host.Services.GetRequiredService<ControlPlaneDataSource>().Limits, 2);
        AssertEffective("scheduler", host.Services.GetRequiredService<SchedulerDataSource>().DataSource, host.Services.GetRequiredService<SchedulerDataSource>().Limits, 4);
        Assert.Same(HostDatabaseLimits.Worker, host.Services.GetRequiredService<HostDatabaseLimits>());
        Assert.Equal(TimeSpan.FromSeconds(35), host.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);
    }

    [Fact]
    public async Task The_api_host_builds_its_two_data_sources_with_the_pinned_limits_and_its_own_pool_sizes()
    {
        await using var host = await TestApiHost.StartAsync(settings: ConnectionStrings());

        AssertEffective("runtime", host.Services.GetRequiredService<RuntimeDataSource>().DataSource, host.Services.GetRequiredService<RuntimeDataSource>().Limits, 20);
        AssertEffective("control", host.Services.GetRequiredService<ControlPlaneDataSource>().DataSource, host.Services.GetRequiredService<ControlPlaneDataSource>().Limits, 10);
        Assert.Null(host.Services.GetService<SchedulerDataSource>()); // the scheduler data source exists only in the Worker
        Assert.Same(HostDatabaseLimits.Api, host.Services.GetRequiredService<HostDatabaseLimits>());
        Assert.Equal(TimeSpan.FromSeconds(35), host.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);
    }

    /// <summary>The shutdown timeout of both hosts is above the calculated worst-case wait of a commit in flight.</summary>
    [Fact]
    public void The_host_shutdown_timeout_is_above_the_worst_case_commit_wait()
    {
        Assert.True(HostDatabaseLimits.ShutdownTimeout > DataSourceLimits.Pinned(HostDatabaseLimits.Api.RuntimePoolSize).WorstCaseCommitWait);
    }

    /// <summary>Negative control: a composition that states no pool sizes gets the API sizes, so a Worker that forgot its
    /// sizes fails the Worker assertion above.</summary>
    [Fact]
    public void A_composition_without_host_limits_gets_the_api_pool_sizes_and_fails_the_worker_assertion()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(ConnectionStrings()).Build();
        services.AddDocRelayPersistence(configuration);
        services.AddDocRelayControlPlane(configuration);
        using var provider = services.BuildServiceProvider();
        var runtime = provider.GetRequiredService<RuntimeDataSource>();
        var control = provider.GetRequiredService<ControlPlaneDataSource>();

        AssertEffective("runtime", runtime.DataSource, runtime.Limits, HostDatabaseLimits.Api.RuntimePoolSize);
        AssertEffective("control", control.DataSource, control.Limits, HostDatabaseLimits.Api.ControlPoolSize);
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertEffective("runtime", runtime.DataSource, runtime.Limits, HostDatabaseLimits.Worker.RuntimePoolSize));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertEffective("control", control.DataSource, control.Limits, HostDatabaseLimits.Worker.ControlPoolSize));
    }

    /// <summary>Negative control: a registration that passed other time limits fails the assertion.</summary>
    [Fact]
    public void A_data_source_built_with_other_time_limits_fails_the_assertion()
    {
        var other = new DataSourceLimits(
            TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(21), TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), maxPoolSize: 20);
        using var source = RuntimeDataSource.Create(Overriding, other);

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertEffective("runtime", source.DataSource, source.Limits, 20));
    }
}
