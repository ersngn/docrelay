using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.UnitTests.Jobs;

/// <summary>T24 (N01 design §10; ADR-016 §8, Amendment A2): the Worker's start-up check of the declared job types.</summary>
public sealed class JobTypeRegistryTests
{
    private static readonly ModuleJobType Send = External("probe.send");
    private static readonly ModuleJobType Note = new("probe.note", JobLane.Default, ExternalOutcomePolicy.None);

    private static ModuleJobType External(string name, ExternalOutcomePolicy policy = ExternalOutcomePolicy.DeadLetterOnAmbiguous) =>
        new(name, JobLane.Email, policy, executionBudget: TimeSpan.FromSeconds(1));

    private static JobTypeRegistry Registry(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        services.AddDocRelayMessaging(new ConfigurationBuilder().Build(), durableIdempotency: false);
        configure(services);
        return services.BuildServiceProvider().GetRequiredService<JobTypeRegistry>();
    }

    private static string Problem(Action<IServiceCollection> configure) =>
        Assert.Throws<InvalidOperationException>(() => Registry(configure).EnsureWorkerReady()).Message;

    [Fact]
    public void Complete_registrations_and_a_host_without_module_jobs_are_ready()
    {
        Registry(static _ => { }).EnsureWorkerReady();
        Registry(static s => s.AddModuleJobType(Send).AddModuleJobType(Note)
            .AddExternalJob<Handler, Executor>(Send).AddDatabaseJob<NoteHandler>(Note).AddJobLaneGate<Gate>(JobLane.Email)).EnsureWorkerReady();
    }

    [Fact]
    public void A_missing_duplicate_or_undeclared_handler_is_refused()
    {
        Assert.Contains("probe.send: 0 handlers", Problem(static s => s.AddModuleJobType(Send)), StringComparison.Ordinal);
        Assert.Contains("probe.send: 2 handlers", Problem(static s => s.AddModuleJobType(Send).AddJobLaneGate<Gate>(JobLane.Email)
            .AddExternalJob<Handler, Executor>(Send).AddExternalJob<Handler, Executor>(Send)), StringComparison.Ordinal);
        Assert.Contains("probe.send: handled but not declared", Problem(static s => s.AddExternalJob<Handler, Executor>(Send)), StringComparison.Ordinal);
        // A handler of another instance with the same name is not a handler of the declared type.
        Assert.Contains("probe.send: 0 handlers", Problem(static s => s.AddModuleJobType(Send).AddExternalJob<Handler, Executor>(External("probe.send"))), StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_executor_and_an_executor_without_a_policy_are_refused()
    {
        Assert.Contains("probe.send: no executor", Problem(static s => s.AddModuleJobType(Send).AddDatabaseJob<NoteHandler>(Send).AddJobLaneGate<Gate>(JobLane.Email)), StringComparison.Ordinal);
        Assert.Contains("probe.note: an executor without an outcome policy", Problem(static s => s.AddModuleJobType(Note).AddExternalJob<Handler, Executor>(Note)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ExternalOutcomePolicy.RetryWithProviderIdempotency)]
    [InlineData(ExternalOutcomePolicy.ReconcileBeforeRetry)]
    public void A_policy_the_runtime_does_not_implement_is_refused(ExternalOutcomePolicy policy)
    {
        var type = External("probe.other", policy);

        Assert.Contains($"probe.other: the policy {policy} is not supported",
            Problem(s => s.AddModuleJobType(type).AddExternalJob<Handler, Executor>(type).AddJobLaneGate<Gate>(JobLane.Email)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_lane_without_or_with_two_gates_is_refused()
    {
        Assert.Contains("probe.send: its lane needs exactly one gate", Problem(static s => s.AddModuleJobType(Send).AddExternalJob<Handler, Executor>(Send)), StringComparison.Ordinal);
        Assert.Contains("probe.send: its lane needs exactly one gate", Problem(static s => s.AddModuleJobType(Send).AddExternalJob<Handler, Executor>(Send)
            .AddJobLaneGate<Gate>(JobLane.Email).AddJobLaneGate<Gate>(JobLane.Email)), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(static () => new ServiceCollection().AddJobLaneGate<Gate>(JobLane.Default));
    }

    [Fact]
    public void A_name_is_declared_once_and_never_a_built_in_one()
    {
        Assert.Throws<InvalidOperationException>(static () => Registry(static s => s.AddModuleJobType(Note).AddModuleJobType(new ModuleJobType("probe.note", JobLane.Default, ExternalOutcomePolicy.None))));
        Assert.Throws<InvalidOperationException>(static () => Registry(static s => s.AddModuleJobType(new ModuleJobType(MessagingJobTypes.EventDeliver, JobLane.Default, ExternalOutcomePolicy.None))));
    }

    /// <summary>ADR-019 Amendment A1: the registry and the container give no module access to a declaration.</summary>
    [Fact]
    public void No_public_member_of_the_registry_exposes_a_declaration()
    {
        var exposed = typeof(JobTypeRegistry).GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly)
            .Select(static m => m.Name).Order(StringComparer.Ordinal);

        Assert.Equal(["EnsureWorkerReady", "GatedLanes", "get_GatedLanes"], exposed);
        Assert.False(typeof(ModuleJobTypeRegistration).IsVisible);
        Assert.False(typeof(ModuleJobHandlerRegistration).IsVisible);
        var services = new ServiceCollection().AddModuleJobType(Send).AddExternalJob<Handler, Executor>(Send);
        Assert.DoesNotContain(services, static d => d.ServiceType == typeof(ModuleJobType));
    }

    private sealed class Handler : IExternalJobHandler
    {
        public Task<ExternalStepPreparation> PrepareAsync(ExternalJobContext job, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ExternalStepResult> RecordAsync(ExternalJobContext job, ExternalStepResult? result, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Executor : IJobExecutor
    {
        public Task<ExternalStepResult> ExecuteAsync(ExternalStepInput input, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NoteHandler : IJobTypeHandler
    {
        public string JobType => "probe.note";

        public ExternalOutcomePolicy ExternalOutcomePolicy => ExternalOutcomePolicy.None;

        public Task<Result<bool>> ApplyAsync(JobRow job, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Gate : IJobLaneGate
    {
        public string? ClosedReason() => "closed";
    }
}
