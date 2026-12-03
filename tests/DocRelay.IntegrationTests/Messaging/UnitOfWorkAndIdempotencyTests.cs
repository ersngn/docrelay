using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// ADR-014 F04 amendment A2–A4 on PostgreSQL: one connection and transaction for the unit of work (U1–U4, U13)
/// and durable idempotency with transaction integration (U5–U12, U14), with the real runtime role.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class UnitOfWorkAndIdempotencyTests(PostgresFixture fixture) : IAsyncLifetime
{
    // Per-test database (xUnit creates a class instance per test): the dispatch queue is global by design
    // (ADR-016), so a test sees only its own pointers (D01 test infrastructure reliability).
    private IsolatedDatabase db = null!;

    private readonly Guid _wa = Guid.CreateVersion7();
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(UnitOfWorkAndIdempotencyTests));
        _h = MessagingHarness.Create(db, faultingStore: true);
        await _h.SeedWorkspaceAsync(_wa);
    }

    // Each item is disposed even if an earlier one fails; null when initialization stopped before creating it.
    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private Task<long> Parents(string name) =>
        _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE workspace_id = $1 AND name = $2", _wa, name);

    private Task<long> Count(string table) => _h.AdminScalarAsync($"SELECT count(*) FROM messaging.{table} WHERE workspace_id = $1", _wa);

    // ---------- U1–U4, U13: the unit of work ----------

    [Fact]
    public async Task U1_two_contexts_share_one_backend_and_one_transaction_with_the_scope_set()
    {
        await using var scope = _h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();

        var (a, b) = await uow.ExecuteAsync(async ct => TransactionOutcome.Rollback((
            await probe.ExecuteInTenantTransactionAsync(c => probe.Database
                .SqlQuery<string>($"SELECT pg_backend_pid()::text || ':' || txid_current()::text || ':' || current_setting('app.workspace_id', true) AS \"Value\"").SingleAsync(c), ct),
            await messaging.ExecuteInTenantTransactionAsync(c => messaging.Database
                .SqlQuery<string>($"SELECT pg_backend_pid()::text || ':' || txid_current()::text || ':' || current_setting('app.workspace_id', true) AS \"Value\"").SingleAsync(c), ct))), Ct);

        Assert.Equal(a, b);
        Assert.EndsWith(":" + _wa, a, StringComparison.Ordinal);
    }

    [Fact]
    public async Task U2_rollback_removes_the_rows_of_every_enlisted_context()
    {
        _h.Faults.FailAfterWrites = true;
        var result = await _h.CreateParentAsync(_wa, "u2-rolled-back", "k-u2-rollback-00001");
        _h.Faults.FailAfterWrites = false;

        Assert.False(result.IsSuccess);
        Assert.Equal(0L, await Parents("u2-rolled-back"));
        Assert.Equal(0L, await Count("outbox_messages"));
        Assert.Equal(0L, await Count("jobs"));
        Assert.Equal(0L, await Count("idempotency_requests"));
    }

    [Fact]
    public async Task U3_no_unit_of_work_without_a_scope_and_no_independent_nesting()
    {
        await using (var scope = _h.Api.CreateAsyncScope())
        {
            var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(_ => Task.FromResult(TransactionOutcome.Commit(0)), Ct));
        }

        await using (var scope = _h.Api.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
            var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
            await uow.ExecuteAsync(async ct =>
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(_ => Task.FromResult(TransactionOutcome.Commit(0)), ct));
                return TransactionOutcome.Rollback(0);
            }, Ct);
        }

        await using (var scope = _h.Api.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
            var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
            await using var own = await probe.Database.BeginTransactionAsync(Ct); // the context's own transaction
            var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
            await uow.ExecuteAsync(async ct =>
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => probe.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct));
                return TransactionOutcome.Rollback(0);
            }, Ct);
        }
    }

    [Fact]
    public async Task U4_connection_returns_to_the_pool_clean_after_commit_and_rollback()
    {
        await using var h = MessagingHarness.Create(db, runtime: csb =>
        {
            csb.MaxPoolSize = 1;
            csb.MinPoolSize = 0;
        });
        await h.SeedWorkspaceAsync(_wa);
        Assert.True((await h.CreateParentAsync(_wa, "u4-commit", "k-u4-commit-0000001")).IsSuccess);
        h.Faults.FailAfterWrites = true;
        Assert.False((await h.CreateParentAsync(_wa, "u4-rollback", "k-u4-rollback-00001")).IsSuccess);

        var source = h.Api.GetRequiredService<RuntimeDataSource>();
        await using var connection = await source.DataSource.OpenConnectionAsync(Ct);
        await using var check = new Npgsql.NpgsqlCommand("SELECT coalesce(current_setting('app.workspace_id', true), '') || '|' || (txid_current_if_assigned() IS NULL)::text", connection);
        Assert.Equal("|true", (string)(await check.ExecuteScalarAsync(Ct))!);
    }

    [Fact]
    public async Task U13_queries_keep_their_own_scoped_transaction_without_a_unit_of_work()
    {
        await using var scope = _h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        Assert.False(scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>().IsActive);

        var count = await probe.ExecuteInTenantTransactionAsync(ct => probe.Parents.CountAsync(ct), Ct);

        Assert.True(count >= 0);
    }

    // ---------- U5–U12, U14: durable idempotency ----------

    [Fact]
    public async Task U5_thirty_two_concurrent_same_key_requests_produce_exactly_one_effect()
    {
        await using var h = MessagingHarness.Create(db, runtime: csb => csb.MaxPoolSize = 40);
        await h.SeedWorkspaceAsync(_wa);

        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => h.CreateParentAsync(_wa, "u5-concurrent", "k-u5-concurrent-001"), Ct)));

        Assert.Equal(1L, await Parents("u5-concurrent"));
        Assert.Equal(1L, await h.AdminScalarAsync("SELECT count(*) FROM messaging.idempotency_requests WHERE workspace_id = $1", _wa));
        var ids = results.Where(r => r.IsSuccess).Select(r => r.Value).Distinct().ToList();
        Assert.Single(ids); // every success is the same resource (owner or replay)
        Assert.All(results.Where(r => !r.IsSuccess), r => Assert.Equal(ErrorCodes.OperationInProgress, r.Error.Code));
    }

    [Fact]
    public async Task U6_U7_conflicting_payload_is_409_and_replay_returns_the_same_resource_without_a_second_effect()
    {
        var first = await _h.CreateParentAsync(_wa, "u6", "k-u6-same-key-00001");
        var replay = await _h.CreateParentAsync(_wa, "u6", "k-u6-same-key-00001");
        var conflict = await _h.CreateParentAsync(_wa, "u6-other", "k-u6-same-key-00001");

        Assert.Equal(first.Value, replay.Value);
        Assert.Equal(ErrorCodes.IdempotencyConflict, conflict.Error.Code);
        Assert.Equal(1L, await Parents("u6"));
        Assert.Equal(0L, await Parents("u6-other"));
        Assert.Equal(1L, await Count("outbox_messages"));
    }

    [Fact]
    public async Task U7b_replay_by_an_unauthorized_actor_is_not_found_and_discloses_no_receipt()
    {
        await _h.CreateParentAsync(_wa, "u7", "k-u7-key-0000000001");
        await using var outsider = MessagingHarness.Create(db, subject: "outsider");

        var result = await outsider.CreateParentAsync(_wa, "u7", "k-u7-key-0000000001");

        Assert.Equal(ErrorCodes.NotFound, result.Error.Code);
    }

    [Fact]
    public async Task U8_exception_after_writes_rolls_everything_back_and_the_retry_runs_once()
    {
        _h.Faults.ThrowAfterWrites = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _h.CreateParentAsync(_wa, "u8", "k-u8-key-0000000001"));
        _h.Faults.ThrowAfterWrites = false;
        Assert.Equal(0L, await Parents("u8"));
        Assert.Equal(0L, await Count("idempotency_requests"));

        Assert.True((await _h.CreateParentAsync(_wa, "u8", "k-u8-key-0000000001")).IsSuccess);
        Assert.Equal(1L, await Parents("u8"));
    }

    [Fact]
    public async Task U9_failure_result_rolls_back_and_the_corrected_retry_reserves()
    {
        _h.Faults.FailAfterWrites = true;
        Assert.False((await _h.CreateParentAsync(_wa, "u9", "k-u9-key-0000000001")).IsSuccess);
        _h.Faults.FailAfterWrites = false;

        Assert.True((await _h.CreateParentAsync(_wa, "u9-corrected", "k-u9-key-0000000001")).IsSuccess);
        Assert.Equal(0L, await Parents("u9"));
        Assert.Equal(1L, await Parents("u9-corrected"));
    }

    [Fact]
    public async Task U10_receipt_failure_rolls_back_the_business_effect()
    {
        _h.Faults.FailComplete = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _h.CreateParentAsync(_wa, "u10", "k-u10-key-000000001"));
        _h.Faults.FailComplete = false;

        Assert.Equal(0L, await Parents("u10"));
        Assert.Equal(0L, await Count("idempotency_requests"));
        Assert.Equal(0L, await Count("outbox_messages"));
    }

    [Fact]
    public async Task U11_killed_connection_mid_transaction_leaves_no_partial_rows_and_the_retry_runs_once()
    {
        _h.Faults.KillConnection = true;
        await Assert.ThrowsAnyAsync<Exception>(() => _h.CreateParentAsync(_wa, "u11", "k-u11-key-000000001"));
        _h.Faults.KillConnection = false;
        Assert.Equal(0L, await Parents("u11"));
        Assert.Equal(0L, await Count("idempotency_requests"));

        Assert.True((await _h.CreateParentAsync(_wa, "u11", "k-u11-key-000000001")).IsSuccess);
        Assert.Equal(1L, await Parents("u11"));
    }

    [Fact]
    public async Task U12_an_expired_key_reserves_again()
    {
        await _h.CreateParentAsync(_wa, "u12", "k-u12-key-000000001");
        await _h.AdminExecAsync("UPDATE messaging.idempotency_requests SET expires_at = now() - interval '1 second' WHERE workspace_id = $1", _wa);

        var again = await _h.CreateParentAsync(_wa, "u12-new", "k-u12-key-000000001");

        Assert.True(again.IsSuccess);
        Assert.Equal(1L, await Parents("u12-new"));
        Assert.Equal(1L, await Count("idempotency_requests"));
    }

    [Fact]
    public async Task U14_production_default_without_the_durable_store_is_503_with_no_effect()
    {
        var services = new ServiceCollection();
        services.AddDocRelayCqrsFor503Probe(db.RuntimeConnectionString);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<IDispatcher>()
            .SendAsync(new CreateParent(_wa, "u14", MessagingHarness.Key("k-u14-key-000000001", "u14")), Ct);

        Assert.Equal(ErrorCodes.ServiceUnavailable, result.Error.Code);
        Assert.Equal(0L, await Parents("u14"));
        Assert.IsType<UnavailableIdempotencyStore>(scope.ServiceProvider.GetRequiredService<IIdempotencyStore>());
    }
}

internal static class FailClosedComposition
{
    /// <summary>The API host's composition with <c>durableIdempotency: false</c> (the shipped default).</summary>
    public static IServiceCollection AddDocRelayCqrsFor503Probe(this IServiceCollection services, string runtime)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}"] = runtime,
        }).Build();
        services.AddSingleton(new Faults());
        BuildingBlocks.Infrastructure.Cqrs.CqrsServiceCollectionExtensions.AddDocRelayCqrs(services);
        BuildingBlocks.Infrastructure.Jobs.MessagingServiceCollectionExtensions.AddDocRelayMessaging(services, configuration, durableIdempotency: false);
        services.AddTenantDbContext<ProbeDbContext>(ProbeDbContext.SchemaName);
        services.AddScoped<BuildingBlocks.Application.Security.ICurrentActor>(_ => new MemberActor("member"));
        BuildingBlocks.Infrastructure.Messaging.IntegrationEventServiceCollectionExtensions.AddIntegrationEvent<ProbeParentCreated>(services, "probe.parent_created");
        BuildingBlocks.Infrastructure.Cqrs.CqrsServiceCollectionExtensions.AddCommandHandler<CreateParent, Guid, CreateParentHandler>(services);
        BuildingBlocks.Infrastructure.Cqrs.CqrsServiceCollectionExtensions.AddRequestAuthorizer<CreateParent, CreateParentAuthorizer>(services);
        return services;
    }
}
