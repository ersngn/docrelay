using DocRelay.BuildingBlocks.Application.Jobs;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>
/// The provider call of a job type with an external step (ADR-016 §5, Amendment A2). The orchestrator calls it once per committed
/// marker, outside every transaction and without a workspace scope. It calls the provider at most once, never retries, uses no
/// database, and reports anything but a definite answer as <see cref="ExternalStepResult.Unknown"/>. An exception counts as unknown.
/// </summary>
public interface IJobExecutor
{
    Task<ExternalStepResult> ExecuteAsync(ExternalStepInput input, CancellationToken cancellationToken);
}
