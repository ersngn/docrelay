using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>The test-only job types of the external step (N01 PR 1; ADR-016 Amendment A2). No product module declares one yet.</summary>
internal static class ProbeJobs
{
    public static readonly ModuleJobType Send = new("probe.send", JobLane.Email, ExternalOutcomePolicy.DeadLetterOnAmbiguous,
        maxAttempts: 8, retryBase: TimeSpan.Zero, retryCap: TimeSpan.Zero, executionBudget: TimeSpan.FromSeconds(20));

    /// <summary>One attempt only: its first claim is its last.</summary>
    public static readonly ModuleJobType SendOnce = new("probe.send_once", JobLane.Email, ExternalOutcomePolicy.DeadLetterOnAmbiguous,
        maxAttempts: 1, retryBase: TimeSpan.Zero, retryCap: TimeSpan.Zero, executionBudget: TimeSpan.FromSeconds(20));

    /// <summary>A provider call of at most a quarter of a second.</summary>
    public static readonly ModuleJobType SendBriefly = new("probe.send_briefly", JobLane.Email, ExternalOutcomePolicy.DeadLetterOnAmbiguous,
        maxAttempts: 8, retryBase: TimeSpan.Zero, retryCap: TimeSpan.Zero, executionBudget: TimeSpan.FromMilliseconds(250));

    /// <summary>A module's database-only job in the default lane.</summary>
    public static readonly ModuleJobType Note = new("probe.note", JobLane.Default, ExternalOutcomePolicy.None);
}

/// <summary>Scripted behaviour and counters of the test-only job, shared by both graphs of a harness.</summary>
internal sealed class ExternalProbe
{
    public const string Secret = "sentinel-7d1c@example.test";

    private int _calls;
    private int _records;

    /// <summary>Provider calls that were started.</summary>
    public int Calls => _calls;

    /// <summary>Recordings that ran (finalization included), committed or not.</summary>
    public int Records => _records;

    public Func<CancellationToken, Task<ExternalStepResult>> Provider { get; set; } = static _ => Task.FromResult(ExternalStepResult.Accepted);

    /// <summary>Prepare ends with this result instead of writing a marker.</summary>
    public ExternalStepResult? EndWith { get; set; }

    /// <summary>The recording returns this effective result instead of the one passed in.</summary>
    public ExternalStepResult? RecordAs { get; set; }

    public Action? AfterMarker { get; set; }

    /// <summary>Runs at the start of every preparation.</summary>
    public Action? OnPrepare { get; set; }

    /// <summary>Runs in every recording, before its writes; the argument is the number of the recording.</summary>
    public Action<int>? OnRecord { get; set; }

    public bool ThrowOnExecutorDispose { get; set; }

    public bool ThrowOnExecutorCreate { get; set; }

    public Func<Task> OnExecutorDispose { get; set; } = static () => Task.CompletedTask;

    public string? GateClosed { get; set; }

    public async Task<ExternalStepResult> CallAsync(ProbeInput input, CancellationToken cancellationToken)
    {
        Assert.Equal(Secret, input.Content); // the input reached the provider call unchanged
        Interlocked.Increment(ref _calls);
        return await Provider(cancellationToken);
    }

    public void Recording()
    {
        var number = Interlocked.Increment(ref _records); // counted with or without a hook
        OnRecord?.Invoke(number);
    }
}

internal sealed class ProbeInput(string content) : ExternalStepInput
{
    public string Content { get; } = content;
}

internal sealed class ProbeGate(ExternalProbe probe) : IJobLaneGate
{
    public string? ClosedReason() => probe.GateClosed;
}

internal sealed class ProbeExecutor : IJobExecutor, IAsyncDisposable
{
    private readonly ExternalProbe probe;

    public ProbeExecutor(ExternalProbe probe)
    {
        this.probe = probe;
        if (probe.ThrowOnExecutorCreate)
        {
            throw new InvalidOperationException($"no trust anchor for {ExternalProbe.Secret}");
        }
    }

    public Task<ExternalStepResult> ExecuteAsync(ExternalStepInput input, CancellationToken cancellationToken) => probe.CallAsync((ProbeInput)input, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await probe.OnExecutorDispose();
        if (probe.ThrowOnExecutorDispose)
        {
            throw new InvalidOperationException($"dispose failed for {ExternalProbe.Secret}");
        }
    }
}

/// <summary>
/// The module side of the test-only job, with the approved recording rule on two probe tables: a parent row is the item
/// (its name is the state: queued, sending, sent, failed or unknown), a child row is one attempt marker (<c>{attempt}:{state}</c>).
/// </summary>
internal sealed class ProbeSendHandler(ProbeDbContext probe, ExternalProbe script) : IExternalJobHandler
{
    public Task<ExternalStepPreparation> PrepareAsync(ExternalJobContext job, CancellationToken cancellationToken) =>
        probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            script.OnPrepare?.Invoke();
            if (!await probe.Parents.AnyAsync(p => p.Id == job.ResourceId, ct))
            {
                return ExternalStepPreparation.CannotRun;
            }

            if (script.EndWith is { } ended)
            {
                return ExternalStepPreparation.End(ended);
            }

            if (await probe.Children.AnyAsync(c => c.ParentId == job.ResourceId && c.Label.EndsWith(":sending"), ct))
            {
                return ExternalStepPreparation.End(ExternalStepResult.Unknown);
            }

            probe.Children.Add(new ProbeChild { Id = Guid.CreateVersion7(), WorkspaceId = job.WorkspaceId, ParentId = job.ResourceId, Label = $"{job.Attempt}:sending" });
            await probe.SaveChangesAsync(ct);
            await SetItemAsync(job.ResourceId, "sending", ct);
            script.AfterMarker?.Invoke();
            return ExternalStepPreparation.Proceed(new ProbeInput(ExternalProbe.Secret));
        }, cancellationToken);

    public Task<ExternalStepResult> RecordAsync(ExternalJobContext job, ExternalStepResult? result, CancellationToken cancellationToken) =>
        probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            script.Recording();
            var open = await probe.Children.AsNoTracking().Where(c => c.ParentId == job.ResourceId && c.Label.EndsWith(":sending")).ToListAsync(ct);
            var own = open.SingleOrDefault(c => c.Label == $"{job.Attempt}:sending");
            var effective = script.RecordAs ?? (result, own, open.Count) switch
            {
                (null, _, 0) => ExternalStepResult.NotAccepted(job.FinalizationCode!),
                (null, _, _) => ExternalStepResult.Unknown,
                (_, null, > 0) => ExternalStepResult.Unknown, // only an older marker is open
                _ => result,
            };
            var state = effective.Kind switch
            {
                ExternalStepResultKind.Accepted => "sent",
                ExternalStepResultKind.Unknown => "unknown",
                _ => "failed",
            };
            foreach (var marker in open)
            {
                var label = marker.Label.Replace("sending", state, StringComparison.Ordinal);
                await probe.Children.Where(c => c.Id == marker.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Label, label), ct);
            }

            var retried = effective.Kind == ExternalStepResultKind.NotAccepted && !job.IsLastAttempt;
            await SetItemAsync(job.ResourceId, retried ? "queued" : state, ct);
            return effective;
        }, cancellationToken);

    private Task<int> SetItemAsync(Guid item, string state, CancellationToken ct) =>
        probe.Parents.Where(p => p.Id == item).ExecuteUpdateAsync(s => s.SetProperty(p => p.Name, state), ct);
}

/// <summary>The database-only job: one child row per run.</summary>
internal sealed class ProbeNoteHandler(ProbeDbContext probe) : IDatabaseJobHandler
{
    public Task<Result<bool>> ApplyAsync(JobRow job, CancellationToken cancellationToken) =>
        probe.ExecuteInTenantTransactionAsync<Result<bool>>(async ct =>
        {
            probe.Children.Add(new ProbeChild { Id = Guid.CreateVersion7(), WorkspaceId = job.WorkspaceId, ParentId = job.ResourceId, Label = "note" });
            await probe.SaveChangesAsync(ct);
            return true;
        }, cancellationToken);
}
