using DocRelay.Api;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.UnitTests.Jobs;

/// <summary>
/// The shipped API composition (no database is contacted: data sources connect lazily). ADR-014 A3 production
/// switch: idempotent writes use the durable PostgreSQL store inside the tenant unit of work, and the API host
/// never resolves the System worker actor.
/// </summary>
public sealed class ApiCompositionTests
{
    private static WebApplication Build()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}"] = "Host=127.0.0.1;Database=composition;Username=docrelay_app",
        });
        ApiHost.ConfigureServices(builder);
        return builder.Build();
    }

    [Fact]
    public async Task Api_host_resolves_the_durable_idempotency_store_and_the_postgres_unit_of_work()
    {
        await using var app = Build();
        await using var scope = app.Services.CreateAsyncScope();

        Assert.IsType<PostgresIdempotencyStore>(scope.ServiceProvider.GetRequiredService<IIdempotencyStore>());
        Assert.IsType<TenantUnitOfWork>(scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>());
    }

    [Fact]
    public async Task Api_host_never_uses_the_system_actor()
    {
        await using var app = Build();
        await using var scope = app.Services.CreateAsyncScope();

        Assert.NotEqual(ActorAudience.System, scope.ServiceProvider.GetRequiredService<ICurrentActor>().Audience);
    }
}
