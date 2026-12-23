using DocRelay.BuildingBlocks.Infrastructure.Jobs;

namespace DocRelay.Worker;

/// <summary>
/// Checks the declared job types before any loop starts (ADR-016 §8, Amendment A2) and stops the Worker's start when one has no handler,
/// no executor, no gate or an unsupported outcome policy. It reads registrations only: no connection and no configuration value.
/// </summary>
internal sealed class JobRuntimeCheckService(JobTypeRegistry jobTypes) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        jobTypes.EnsureWorkerReady();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
