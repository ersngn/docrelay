namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>What one cycle of a gated lane did (no identifiers).</summary>
/// <param name="Claimed">Pointers processed.</param>
/// <param name="ClosedReason">The gate's reason when it was closed; the lane claimed nothing more.</param>
/// <param name="PausedUntil">Set while the lane is paused.</param>
public sealed record JobLaneCycleReport(int Claimed, string? ClosedReason, DateTimeOffset? PausedUntil);
