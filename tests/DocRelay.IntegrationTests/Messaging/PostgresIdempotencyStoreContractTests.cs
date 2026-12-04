using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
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

    /// <summary>
    /// One request's unit of work, held open across test steps through the production executor
    /// (<see cref="ITenantUnitOfWork.ExecuteAsync{T}"/>): its work processes the queued store operations inside the
    /// owner's own flow, one at a time, until the test commits or rolls back. Two requests run concurrently, each in its
    /// own DI scope, exactly like two API requests.
    /// </summary>
    private sealed class Request : IAsyncDisposable
    {
        private readonly AsyncServiceScope _scope;
        private readonly Channel<Func<Task<TransactionOutcome<int>?>>> _mailbox = Channel.CreateUnbounded<Func<Task<TransactionOutcome<int>?>>>();
        private readonly Task<int> _transaction;

        public Request(ServiceProvider services, Guid workspace)
        {
            _scope = services.CreateAsyncScope();
            _scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(workspace);
            var store = _scope.ServiceProvider.GetRequiredService<PostgresIdempotencyStore>();
            Store = store;
            _transaction = _scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>().ExecuteAsync(async ct =>
            {
                await foreach (var message in _mailbox.Reader.ReadAllAsync(ct))
                {
                    if (await message() is { } outcome)
                    {
                        return outcome;
                    }
                }

                return TransactionOutcome.Rollback(0);
            }, Ct);
        }

        private PostgresIdempotencyStore Store { get; }

        /// <summary>Runs <paramref name="operation"/> inside this request's transaction (in its owner flow).</summary>
        public Task<T> RunAsync<T>(Func<PostgresIdempotencyStore, Task<T>> operation)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _mailbox.Writer.TryWrite(async () =>
            {
                try
                {
                    done.SetResult(await operation(Store));
                }
                catch (Exception error)
                {
                    done.SetException(error);
                }

                return null;
            });
            return done.Task;
        }

        public Task CommitAsync() => EndAsync(TransactionOutcome.Commit(0));

        public Task RollbackAsync() => EndAsync(TransactionOutcome.Rollback(0));

        private async Task EndAsync(TransactionOutcome<int> outcome)
        {
            _mailbox.Writer.TryWrite(() => Task.FromResult<TransactionOutcome<int>?>(outcome));
            await _transaction;
        }

        public async ValueTask DisposeAsync()
        {
            _mailbox.Writer.TryComplete(); // still open: the work ends and the executor rolls back
            await Record.ExceptionAsync(() => _transaction);
            await _scope.DisposeAsync();
        }
    }

    private Request BeginAsync(Guid workspace) => new(_h.Api, workspace);

    /// <summary>Waits (condition, not a fixed delay) until a backend of this database waits for a lock.</summary>
    private async Task WaitForLockWaitAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (await _h.AdminScalarAsync("""
            SELECT count(*) FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid
            WHERE NOT l.granted AND a.datname = current_database()
            """) == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "no backend ever waited for the owner's lock");
            await Task.Delay(20, Ct);
        }
    }

    private static IdempotencyScope Scope(Guid workspace, string actor = "a1", string operation = "op", string key = "contract-key-000001") =>
        new(workspace, Actor(actor), operation, key);

    private static DateTimeOffset Expiry => DateTimeOffset.UtcNow.AddHours(24);

    private async Task CommitReceiptAsync(IdempotencyScope scope, string payload, Guid resource)
    {
        await using var owner = BeginAsync(scope.WorkspaceId);
        var reservation = await owner.RunAsync(s => s.ReserveAsync(scope, Fingerprint(payload), Expiry, Ct));
        Assert.Equal(IdempotencyReservationStatus.Reserved, reservation.Status);
        await owner.RunAsync(async s =>
        {
            await s.CompleteAsync(scope, reservation.ReservationId, new IdempotencyReceipt(resource, 201), Ct);
            return 0;
        });
        await owner.CommitAsync();
    }

    [Fact]
    public async Task Committed_receipt_replays_for_the_same_payload_and_conflicts_for_another()
    {
        var resource = Guid.CreateVersion7();
        await CommitReceiptAsync(Scope(_wa), "a", resource);

        await using var again = BeginAsync(_wa);
        var replay = await again.RunAsync(s => s.ReserveAsync(Scope(_wa), Fingerprint("a"), Expiry, Ct));
        var conflict = await again.RunAsync(s => s.ReserveAsync(Scope(_wa), Fingerprint("b"), Expiry, Ct));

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

        await using var request = BeginAsync(other.WorkspaceId);
        var reservation = await request.RunAsync(s => s.ReserveAsync(other, Fingerprint("b"), Expiry, Ct));

        Assert.Equal(IdempotencyReservationStatus.Reserved, reservation.Status);
        Assert.Null(reservation.Receipt);
    }

    [Fact]
    public async Task Waiter_blocks_on_the_uncommitted_owner_then_replays_after_commit()
    {
        var resource = Guid.CreateVersion7();
        await using var owner = BeginAsync(_wa);
        var reserved = await owner.RunAsync(s => s.ReserveAsync(Scope(_wa), Fingerprint("a"), Expiry, Ct));
        await using var waiter = BeginAsync(_wa);

        var pending = waiter.RunAsync(s => s.ReserveAsync(Scope(_wa), Fingerprint("a"), Expiry, Ct));
        await WaitForLockWaitAsync(); // the waiter's backend waits on a PostgreSQL lock (the unique key) …
        Assert.False(pending.IsCompleted); // … not answered from an application lock

        await owner.RunAsync(async s =>
        {
            await s.CompleteAsync(Scope(_wa), reserved.ReservationId, new IdempotencyReceipt(resource, 201), Ct);
            return 0;
        });
        await owner.CommitAsync();
        var outcome = await pending;

        Assert.Equal(IdempotencyReservationStatus.Replay, outcome.Status);
        Assert.Equal(resource, outcome.Receipt!.ResourceId);
    }

    [Fact]
    public async Task Waiter_reserves_after_the_owner_rolls_back()
    {
        await using var owner = BeginAsync(_wa);
        await owner.RunAsync(s => s.ReserveAsync(Scope(_wa), Fingerprint("a"), Expiry, Ct));
        await using var waiter = BeginAsync(_wa);

        var pending = waiter.RunAsync(s => s.ReserveAsync(Scope(_wa), Fingerprint("b"), Expiry, Ct));
        await WaitForLockWaitAsync();
        Assert.False(pending.IsCompleted);
        await owner.RollbackAsync();

        Assert.Equal(IdempotencyReservationStatus.Reserved, (await pending).Status);
    }

    [Fact]
    public async Task Lock_timeout_reports_in_progress()
    {
        await using var h = MessagingHarness.Create(db);
        h.Api.GetRequiredService<DurableIdempotencyOptions>().LockTimeout = TimeSpan.FromMilliseconds(300);
        await using var owner = new Request(h.Api, _wa);
        await owner.RunAsync(s => s.ReserveAsync(Scope(_wa, key: "contract-key-timeout"), Fingerprint("a"), Expiry, Ct));

        await using var waiter = new Request(h.Api, _wa);
        var outcome = await waiter.RunAsync(s => s.ReserveAsync(Scope(_wa, key: "contract-key-timeout"), Fingerprint("a"), Expiry, Ct));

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
