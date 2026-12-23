namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>
/// Whether a lane may claim now (Amendment A2). Checked before every claim: a closed gate uses no attempt, so the jobs stay queued.
/// </summary>
public interface IJobLaneGate
{
    /// <summary>Why the lane is closed (a setting or dependency name, never a value), or null when it is open.</summary>
    string? ClosedReason();
}
