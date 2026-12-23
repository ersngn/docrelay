using DocRelay.BuildingBlocks.Application.Cqrs;

namespace DocRelay.BuildingBlocks.Application.Jobs;

/// <summary>
/// Prepares attempt <see cref="ClaimedPointer.Attempt"/> of a job with an external step (ADR-016 §5, Amendment A2), in its own
/// tenant unit of work between <see cref="StartJobCommand"/> and the provider call: it commits the durable attempt marker, or
/// returns a result without a provider call.
/// </summary>
public sealed record PrepareExternalStepCommand(ClaimedPointer Pointer) : ICommand<PrepareExternalStepOutcome>;
