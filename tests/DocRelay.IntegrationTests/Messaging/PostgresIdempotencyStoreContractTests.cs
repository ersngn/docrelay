using System.Security.Cryptography;
using System.Text;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// The transactional contract of <see cref="PostgresIdempotencyStore"/> (ADR-014 F04 amendment A3), on
/// PostgreSQL as the runtime role. Each "request" is its own DI scope + tenant unit of work.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class PostgresIdempotencyStoreContractTests(PostgresFixture fixture) : IAsyncLifetime
{
    // Per-test database (xUnit creates a class instance per test): the dispatch queue is global by design
    // (ADR-016), so a test sees only its own pointers (D01 test infrastructure reliability).
    private IsolatedDatabase db = null!;

    private readonly Guid _wa = Guid.CreateVersion7();
    private readonly Guid _wb = Guid.CreateVersion7();
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(PostgresIdempotencyStoreContractTests));
        _h = MessagingHarness.Create(db);
        await _h.SeedWorkspaceAsync(_wa);
        await _h.SeedWorkspaceAsync(_wb);
    }

    // Each item is disposed even if an earlier one fails; null when initialization stopped before creating it.
    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private static byte[] Fingerprint(string payload) => SHA256.HashData(Encoding.UTF8.GetBytes(payload));

    private static string Actor(string subject) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(subject)));

    private sealed class Request : IAsyncDisposable
    {
        private readonly AsyncServiceScope _scope;

        public Request(ServiceProvider services, Guid workspace)
        {
            _scope = services.CreateAsyncScope();
            _scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(workspace);
            UnitOfWork = _scope.ServiceProvider.GetRequiredService<TenantUnitOfWork>();
            Store = _scope.ServiceProvider.GetRequiredService<PostgresIdempotencyStore>();
        }

        public TenantUnitOfWork UnitOfWork { get; }

        public PostgresIdempotencyStore Store { get; }

        public async ValueTask DisposeAsync()
        {
            await UnitOfWork.RollbackAsync(CancellationToken.None);
            await _scope.DisposeAsync();
        }
    }

    private async Task<Request> BeginAsync(Guid workspace)
    {
        var request = new Request(_h.Api, workspace);
        await request.UnitOfWork.BeginAsync(Ct);
        return request;
    }

    private static IdempotencyScope Scope(Guid workspace, string actor = "a1", string operation = "op", string key = "contract-key-000001") =>
        new(workspace, Actor(actor), operation, key);

    private static DateTimeOffset Expiry => DateTimeOffset.UtcNow.AddHours(24);

    private async Task CommitReceiptAsync(IdempotencyScope scope, string payload, Guid resource)
    {
        await using var owner = await BeginAsync(scope.WorkspaceId);
        var reservation = await owner.Store.ReserveAsync(scope, Fingerprint(payload), Expiry, Ct);
        Assert.Equal(IdempotencyReservationStatus.Reserved, reservation.Status);
        await owner.Store.CompleteAsync(scope, reservation.ReservationId, new IdempotencyReceipt(resource, 201), Ct);
        await owner.UnitOfWork.CommitAsync(Ct);
    }

    [Fact]
    public async Task Committed_receipt_replays_for_the_same_payload_and_conflicts_for_another()
    {
        var resource = Guid.CreateVersion7();
        await CommitReceiptAsync(Scope(_wa), "a", resource);

        await using var again = await BeginAsync(_wa);
        var replay = await again.Store.ReserveAsync(Scope(_wa), Fingerprint("a"), Expiry, Ct);
        var conflict = await again.Store.ReserveAsync(Scope(_wa), Fingerprint("b"), Expiry, Ct);

        Assert.Equal(IdempotencyReservationStatus.Replay, replay.Status);
        Assert.Equal(new IdempotencyReceipt(resource, 201), replay.Receipt);
        Assert.Equal(IdempotencyReservationStatus.Conflict, conflict.Status);
    }

    [Theory]
    [InlineData("workspace")]
    [InlineData("actor")]
    [InlineData("operation")]
    [InlineData("key")]
    public async Task Scopes_are_fully_isolated(string dimension)
    {
        await CommitReceiptAsync(Scope(_wa), "a", Guid.CreateVersion7());
        var other = dimension switch
        {
            "workspace" => Scope(_wb),
            "actor" => Scope(_wa, actor: "a2"),
            "operation" => Scope(_wa, operation: "op2"),
            _ => Scope(_wa, key: "contract-key-000002"),
        };

        await using var request = await BeginAsync(other.WorkspaceId);
        var reservation = await request.Store.ReserveAsync(other, Fingerprint("b"), Expiry, Ct);

        Assert.Equal(IdempotencyReservationStatus.Reserved, reservation.Status);
        Assert.Null(reservation.Receipt);
    }

    [Fact]
    public async Task Waiter_blocks_on_the_uncommitted_owner_then_replays_after_commit()
    {
        var resource = Guid.CreateVersion7();
        await using var owner = await BeginAsync(_wa);
        var reserved = await owner.Store.ReserveAsync(Scope(_wa), Fingerprint("a"), Expiry, Ct);
        await using var waiter = await BeginAsync(_wa);

        var pending = waiter.Store.ReserveAsync(Scope(_wa), Fingerprint("a"), Expiry, Ct);
        await Task.Delay(300, Ct);
        Assert.False(pending.IsCompleted); // blocked on the unique key, not answered from an application lock

        await owner.Store.CompleteAsync(Scope(_wa), reserved.ReservationId, new IdempotencyReceipt(resource, 201), Ct);
        await owner.UnitOfWork.CommitAsync(Ct);
        var outcome = await pending;

        Assert.Equal(IdempotencyReservationStatus.Replay, outcome.Status);
        Assert.Equal(resource, outcome.Receipt!.ResourceId);
    }

    [Fact]
    public async Task Waiter_reserves_after_the_owner_rolls_back()
    {
        await using var owner = await BeginAsync(_wa);
        await owner.Store.ReserveAsync(Scope(_wa), Fingerprint("a"), Expiry, Ct);
        await using var waiter = await BeginAsync(_wa);

        var pending = waiter.Store.ReserveAsync(Scope(_wa), Fingerprint("b"), Expiry, Ct);
        await Task.Delay(300, Ct);
        await owner.UnitOfWork.RollbackAsync(Ct);

        Assert.Equal(IdempotencyReservationStatus.Reserved, (await pending).Status);
    }

    [Fact]
    public async Task Lock_timeout_reports_in_progress()
    {
        await using var h = MessagingHarness.Create(db);
        h.Api.GetRequiredService<DurableIdempotencyOptions>().LockTimeout = TimeSpan.FromMilliseconds(300);
        await using var owner = new Request(h.Api, _wa);
        await owner.UnitOfWork.BeginAsync(Ct);
        await owner.Store.ReserveAsync(Scope(_wa, key: "contract-key-timeout"), Fingerprint("a"), Expiry, Ct);

        await using var waiter = new Request(h.Api, _wa);
        await waiter.UnitOfWork.BeginAsync(Ct);
        var outcome = await waiter.Store.ReserveAsync(Scope(_wa, key: "contract-key-timeout"), Fingerprint("a"), Expiry, Ct);

        Assert.Equal(IdempotencyReservationStatus.InProgress, outcome.Status);
    }

    [Fact]
    public async Task Without_an_active_unit_of_work_the_store_is_unavailable()
    {
        await using var scope = _h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        var store = scope.ServiceProvider.GetRequiredService<PostgresIdempotencyStore>();

        var outcome = await store.ReserveAsync(Scope(_wa), Fingerprint("a"), Expiry, Ct);

        Assert.Equal(IdempotencyReservationStatus.Unavailable, outcome.Status);
    }
}
