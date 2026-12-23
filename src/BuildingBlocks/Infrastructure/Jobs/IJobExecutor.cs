using DocRelay.BuildingBlocks.Application.Jobs;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>
/// The provider call of a job type with an external step (ADR-016 §5, Amendment A2). The orchestrator calls it once per committed
/// marker, outside every transaction and without a workspace scope. It calls the provider at most once, never retries, uses no
/// database, and reports anything but a definite answer as <see cref="ExternalStepResult.Unknown"/>. An exception counts as unknown.
/// <para>The token carries the type's time limit. A call that has not returned after the limit and
/// <see cref="JobRuntimeOptions.ExecutionGrace"/> is recorded as unknown while it still runs, and the lane goes on: a later call, for
/// another job, can then overlap with it. Disposing the executor's scope never delays the result either, so it can run beside the
/// recording and the next call. Whatever executors share must therefore be safe for concurrent use.</para>
/// </summary>
public interface IJobExecutor
{
    Task<ExternalStepResult> ExecuteAsync(ExternalStepInput input, CancellationToken cancellationToken);
}
