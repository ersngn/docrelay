namespace DocRelay.BuildingBlocks.Application.Jobs;

/// <summary>
/// The answer of <see cref="PrepareExternalStepCommand"/>. The input stays in memory and has a redacted text form
/// (<see cref="ExternalStepInput"/>).
/// </summary>
public sealed record PrepareExternalStepOutcome(PrepareExternalStepStatus Status, JobStatus JobStatus, ExternalStepInput? Input = null, ExternalStepResult? Result = null);
