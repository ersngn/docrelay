using DocRelay.BuildingBlocks.Application.Jobs;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>One processed pointer, for the lane runner's backpressure (Amendment A2).</summary>
/// <param name="JobId">The job.</param>
/// <param name="Outcome">How it was left.</param>
/// <param name="ProviderResult">What the provider call returned; null when no provider was called for this claim.</param>
public sealed record JobStepReport(Guid JobId, JobStepOutcome Outcome, ExternalStepResult? ProviderResult);
