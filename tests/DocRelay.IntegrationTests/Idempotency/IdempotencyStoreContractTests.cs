using System.Security.Cryptography;
using System.Text;
using DocRelay.BuildingBlocks.Application.Idempotency;

namespace DocRelay.IntegrationTests.Idempotency;

/// <summary>
/// The behavioural contract every <see cref="IIdempotencyStore"/> must satisfy (ADR-014 §4, API guide §3,
/// API-08). The durable PostgreSQL store (proposed F04-T04) must derive from this suite and pass it on a
/// real database with RLS.
/// </summary>
public abstract class IdempotencyStoreContractTests
{
    protected static readonly DateTimeOffset Start = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);
    protected static readonly Guid WorkspaceA = Guid.Parse("0193f000-0000-7000-8000-00000000000a");
    protected static readonly Guid WorkspaceB = Guid.Parse("0193f000-0000-7000-8000-00000000000b");

    protected ManualClock Clock { get; } = new(Start);

    protected abstract IIdempotencyStore CreateStore();

    private static IdempotencyScope Scope(Guid? workspace = null, string actor = "actor-1", string operation = "probe.create", string key = "key-0000000000000001") =>
        new(workspace ?? WorkspaceA, actor, operation, key);

    private static byte[] Fingerprint(string payload) => SHA256.HashData(Encoding.UTF8.GetBytes(payload));

    private DateTimeOffset Expiry => Clock.GetUtcNow().AddHours(24);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task First_use_reserves_the_key()
    {
        var store = CreateStore();

        var reservation = await store.ReserveAsync(Scope(), Fingerprint("a"), Expiry, Ct);

        Assert.Equal(IdempotencyReservationStatus.Reserved, reservation.Status);
        Assert.NotEqual(Guid.Empty, reservation.ReservationId);
    }

    [Fact]
    public async Task Same_key_and_payload_after_completion_replays_the_receipt()
    {
        var store = CreateStore();
        var first = await store.ReserveAsync(Scope(), Fingerprint("a"), Expiry, Ct);
        var receipt = new IdempotencyReceipt(Guid.CreateVersion7(), 201);
        await store.CompleteAsync(Scope(), first.ReservationId, receipt, Ct);

        var second = await store.ReserveAsync(Scope(), Fingerprint("a"), Expiry, Ct);

        Assert.Equal(IdempotencyReservationStatus.Replay, second.Status);
        Assert.Equal(receipt, second.Receipt);
    }

    [Fact]
    public async Task Same_key_with_different_payload_conflicts_before_and_after_completion()
    {
        var store = CreateStore();
        var first = await store.ReserveAsync(Scope(), Fingerprint("a"), Expiry, Ct);

        Assert.Equal(IdempotencyReservationStatus.Conflict, (await store.ReserveAsync(Scope(), Fingerprint("b"), Expiry, Ct)).Status);

        await store.CompleteAsync(Scope(), first.ReservationId, new IdempotencyReceipt(null, 200), Ct);

        Assert.Equal(IdempotencyReservationStatus.Conflict, (await store.ReserveAsync(Scope(), Fingerprint("b"), Expiry, Ct)).Status);
    }

    [Fact]
    public async Task Same_key_and_payload_while_running_is_in_progress()
    {
        var store = CreateStore();
        await store.ReserveAsync(Scope(), Fingerprint("a"), Expiry, Ct);

        var second = await store.ReserveAsync(Scope(), Fingerprint("a"), Expiry, Ct);

        Assert.Equal(IdempotencyReservationStatus.InProgress, second.Status);
    }

    [Theory]
    [InlineData("workspace")]
    [InlineData("actor")]
    [InlineData("operation")]
    [InlineData("key")]
    public async Task Scopes_are_fully_isolated(string dimension)
    {
        var store = CreateStore();
        var first = await store.ReserveAsync(Scope(), Fingerprint("a"), Expiry, Ct);
        await store.CompleteAsync(Scope(), first.ReservationId, new IdempotencyReceipt(Guid.CreateVersion7(), 201), Ct);

        var other = dimension switch
        {
            "workspace" => Scope(workspace: WorkspaceB),
            "actor" => Scope(actor: "actor-2"),
            "operation" => Scope(operation: "probe.other"),
            _ => Scope(key: "key-0000000000000002"),
        };

        // A different payload in another scope must neither conflict nor replay the first scope's receipt.
        var reservation = await store.ReserveAsync(other, Fingerprint("b"), Expiry, Ct);

        Assert.Equal(IdempotencyReservationStatus.Reserved, reservation.Status);
        Assert.Null(reservation.Receipt);
    }

    [Fact]
    public async Task Concurrent_reservations_of_one_key_have_exactly_one_owner()
    {
        var store = CreateStore();

        var reservations = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ =>
            Task.Run(() => store.ReserveAsync(Scope(), Fingerprint("a"), Expiry, Ct), Ct)));

        Assert.Single(reservations, r => r.Status == IdempotencyReservationStatus.Reserved);
        Assert.All(reservations.Where(r => r.Status != IdempotencyReservationStatus.Reserved),
            r => Assert.Equal(IdempotencyReservationStatus.InProgress, r.Status));
    }

    [Fact]
    public async Task Abandoned_reservation_frees_the_key_for_a_corrected_retry()
    {
        var store = CreateStore();
        var first = await store.ReserveAsync(Scope(), Fingerprint("a"), Expiry, Ct);

        await store.AbandonAsync(Scope(), first.ReservationId, Ct);
        var retry = await store.ReserveAsync(Scope(), Fingerprint("b"), Expiry, Ct);

        Assert.Equal(IdempotencyReservationStatus.Reserved, retry.Status);
    }

    [Fact]
    public async Task Abandon_by_a_stale_reservation_does_not_release_a_newer_owner()
    {
        var store = CreateStore();
        var first = await store.ReserveAsync(Scope(), Fingerprint("a"), Expiry, Ct);
        await store.AbandonAsync(Scope(), first.ReservationId, Ct);
        await store.ReserveAsync(Scope(), Fingerprint("a"), Expiry, Ct);

        await store.AbandonAsync(Scope(), first.ReservationId, Ct);

        Assert.Equal(IdempotencyReservationStatus.InProgress, (await store.ReserveAsync(Scope(), Fingerprint("a"), Expiry, Ct)).Status);
    }

    [Fact]
    public async Task Expired_entries_are_treated_as_absent()
    {
        var store = CreateStore();
        var first = await store.ReserveAsync(Scope(), Fingerprint("a"), Clock.GetUtcNow().AddHours(24), Ct);
        await store.CompleteAsync(Scope(), first.ReservationId, new IdempotencyReceipt(Guid.CreateVersion7(), 201), Ct);

        Clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1));
        var later = await store.ReserveAsync(Scope(), Fingerprint("b"), Expiry, Ct);

        Assert.Equal(IdempotencyReservationStatus.Reserved, later.Status);
    }
}

public sealed class InMemoryIdempotencyStoreContractTests : IdempotencyStoreContractTests
{
    protected override IIdempotencyStore CreateStore() => new InMemoryIdempotencyStore(Clock);
}
