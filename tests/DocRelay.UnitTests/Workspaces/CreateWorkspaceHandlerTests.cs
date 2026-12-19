using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Workspaces.Application;
using DocRelay.Workspaces.Application.Bootstrap;

namespace DocRelay.UnitTests.Workspaces;

/// <summary>
/// Phase B and C ownership in the handler (design I-10, I-12, B4/B5; ADR-015 A9.4): phase C runs only after the executor
/// returned a verified phase B commit, without the request's cancellation, and never turns that creation into an error; a
/// failed or refused commit propagates (never 201) and never completes the reservation; a lost registry race is a retryable
/// 409 with no side effect; an unavailable unit of work is 503 before anything runs.
/// </summary>
public sealed class CreateWorkspaceHandlerTests
{
    private static readonly Guid User = Guid.CreateVersion7();
    private static readonly Guid Reserved = Guid.CreateVersion7();

    private sealed class UnitOfWork(bool available = true, Exception? commitFailure = null, Action? afterWork = null) : ITenantUnitOfWork
    {
        public bool IsAvailable => available;

        public bool IsActive => false;

        public int Executions { get; private set; }

        public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken)
        {
            Executions++;
            var outcome = await work(cancellationToken);
            afterWork?.Invoke();
            if (outcome.Commits && commitFailure is not null)
            {
                throw commitFailure;
            }

            return outcome.Value;
        }
    }

    private sealed class Store(WorkspaceInsertResult insert = WorkspaceInsertResult.Inserted) : IWorkspaceStore
    {
        public Task<WorkspaceDetails?> ReadAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult<WorkspaceDetails?>(new(workspaceId, "Acme", "active", "owner", "active", "en", "Etc/UTC", "TR", "TRY", 1, Guid.CreateVersion7(), 1));

        public Task<WorkspaceInsertResult> InsertAsync(NewWorkspace workspace, CancellationToken cancellationToken) => Task.FromResult(insert);

        // The W02 members are not used by CreateWorkspace.
        public Task<LockedRegistry?> LockRegistryAsync(Guid workspaceId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<LockedMembership?> LockMembershipAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<string?> ReadStatusAsync(Guid workspaceId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SettingsDetails?> LockSettingsAsync(Guid workspaceId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SettingsDetails?> ReadSettingsAsync(Guid workspaceId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> UpdateRegistryAsync(
            Guid workspaceId, long expectedVersion, string name, string locale, string timeZone, DateTimeOffset now, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> UpdateSettingsAsync(
            Guid settingsId, long expectedVersion, string defaultAccessPolicy, Guid? defaultReminderPolicyId, DateTimeOffset now,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Outbox : IOutbox
    {
        public List<object> Events { get; } = [];

        public Task<Guid> EnqueueAsync<TEvent>(TEvent payload, IntegrationEventMetadata metadata, CancellationToken cancellationToken)
            where TEvent : class
        {
            Events.Add(payload);
            return Task.FromResult(Guid.CreateVersion7());
        }
    }

    private sealed class ControlPlane(Exception? failure = null) : IControlPlaneTransaction
    {
        public List<CancellationToken> Tokens { get; } = [];

        public async Task<T> ExecuteAsync<T>(ControlPlaneTransactionOptions options, Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken)
        {
            Tokens.Add(cancellationToken);
            if (failure is not null)
            {
                throw failure;
            }

            return (await work(cancellationToken)).Value;
        }
    }

    private sealed class Reservations : ICreationReservationStore
    {
        public List<Guid?> Completions { get; } = [];

        public Task LockUserAsync(Guid userId, CancellationToken cancellationToken) => Task.CompletedTask;

        public List<string> Calls { get; } = [];

        public Task<ReservationRecord?> FindForUpdateAsync(Guid userId, string idempotencyKey, CancellationToken cancellationToken)
        {
            Calls.Add("lock");
            return Task.FromResult<ReservationRecord?>(null);
        }

        public static readonly DateTimeOffset Clock = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

        public Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken)
        {
            Calls.Add("clock");
            return Task.FromResult(Clock);
        }

        public Task<(int Count, DateTimeOffset? Oldest)> CountCreatedSinceAsync(Guid userId, DateTimeOffset since, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> TryInsertAsync(NewReservation reservation, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> TakeOverAsync(Guid reservationId, Guid userId, Guid leaseToken, DateTimeOffset leaseUntil, CancellationToken cancellationToken) => throw new NotSupportedException();

        public List<DateTimeOffset> CompletedAt { get; } = [];

        public Task<bool> CompleteAsync(Guid reservationId, Guid userId, Guid? leaseToken, DateTimeOffset completedAt, CancellationToken cancellationToken)
        {
            Calls.Add("complete");
            CompletedAt.Add(completedAt);
            Completions.Add(leaseToken);
            return Task.FromResult(true);
        }
    }

    private sealed class Log : IWorkspaceBootstrapLog
    {
        public List<string> Events { get; } = [];

        public void CompletionFenceMissed(Guid reservationId) => Events.Add("fence");

        public void CompletionFailed(Guid reservationId, string errorType) => Events.Add($"failed:{errorType}");

        public void CreationRaceLost(Guid workspaceId) => Events.Add("race");
    }

    private static readonly CreateWorkspaceCommand Command = new("Acme", "TR", "en", "Etc/UTC", "w01-0123456789abcdef");

    private static (CreateWorkspaceHandler Handler, WorkspaceBootstrapState State) Handler(
        UnitOfWork unitOfWork, Store store, Outbox outbox, ControlPlane controlPlane, Reservations reservations, Log log)
    {
        var state = new WorkspaceBootstrapState();
        state.Record(BootstrapMode.Create, Guid.CreateVersion7(), Reserved, User, Guid.NewGuid());
        return (new CreateWorkspaceHandler(state, unitOfWork, store, outbox, controlPlane, reservations, log, new WorkspaceBootstrapOptions()), state);
    }

    [Fact]
    public async Task B5_a_cancelled_or_failing_phase_C_after_a_verified_commit_is_still_a_success()
    {
        using var request = new CancellationTokenSource();
        var unitOfWork = new UnitOfWork(afterWork: request.Cancel); // the client goes away right after phase B committed
        var controlPlane = new ControlPlane(new OperationCanceledException());
        var log = new Log();
        var (handler, _) = Handler(unitOfWork, new Store(), new Outbox(), controlPlane, new Reservations(), log);

        var result = await handler.HandleAsync(Command, request.Token);

        Assert.True(result.IsSuccess);
        Assert.Equal(Reserved, result.Value.Workspace.Id);
        var token = Assert.Single(controlPlane.Tokens);
        Assert.False(token.CanBeCanceled); // phase C never runs on the request's cancellation
        Assert.Equal(["failed:OperationCanceledException"], log.Events);
    }

    [Fact]
    public async Task Phase_C_completes_the_reservation_with_its_lease_token_after_the_commit()
    {
        var outbox = new Outbox();
        var reservations = new Reservations();
        var (handler, _) = Handler(new UnitOfWork(), new Store(), outbox, new ControlPlane(), reservations, new Log());

        Assert.True((await handler.HandleAsync(Command, CancellationToken.None)).IsSuccess);
        Assert.Equal(2, outbox.Events.Count);
        Assert.NotNull(Assert.Single(reservations.Completions)); // fenced by the lease token
        Assert.Equal(["lock", "clock", "complete"], reservations.Calls); // row lock, then the database clock, then the update
        Assert.Equal(Reservations.Clock, Assert.Single(reservations.CompletedAt));
    }

    [Fact]
    public async Task B4_a_refused_or_ambiguous_commit_propagates_and_never_completes_the_reservation()
    {
        var controlPlane = new ControlPlane();
        var reservations = new Reservations();
        var (handler, _) = Handler(new UnitOfWork(commitFailure: new InvalidOperationException("commit outcome unknown")), new Store(), new Outbox(), controlPlane, reservations, new Log());

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(Command, CancellationToken.None));
        Assert.Empty(controlPlane.Tokens);
        Assert.Empty(reservations.Completions);
    }

    [Fact]
    public async Task A_lost_registry_race_is_a_retryable_409_without_events_or_completion()
    {
        var outbox = new Outbox();
        var controlPlane = new ControlPlane();
        var log = new Log();
        var (handler, state) = Handler(new UnitOfWork(), new Store(WorkspaceInsertResult.AlreadyExists), outbox, controlPlane, new Reservations(), log);

        var result = await handler.HandleAsync(Command, CancellationToken.None);

        Assert.Equal(ErrorCodes.OperationInProgress, result.Error.Code);
        Assert.Equal(TimeSpan.FromSeconds(2), state.RetryAfter);
        Assert.Empty(outbox.Events);
        Assert.Empty(controlPlane.Tokens);
        Assert.Equal(["race"], log.Events);
    }

    [Fact]
    public async Task An_unavailable_unit_of_work_is_503_before_anything_runs()
    {
        var unitOfWork = new UnitOfWork(available: false);
        var controlPlane = new ControlPlane();
        var (handler, _) = Handler(unitOfWork, new Store(), new Outbox(), controlPlane, new Reservations(), new Log());

        var result = await handler.HandleAsync(Command, CancellationToken.None);

        Assert.Equal(ErrorCodes.ServiceUnavailable, result.Error.Code);
        Assert.Equal(0, unitOfWork.Executions);
        Assert.Empty(controlPlane.Tokens);
    }
}
