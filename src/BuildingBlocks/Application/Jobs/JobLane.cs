namespace DocRelay.BuildingBlocks.Application.Jobs;

/// <summary>
/// The dispatch queue lane of a job type (ADR-016 Amendment A2): a Worker claims each lane in its own loop, so slow or
/// switched-off work of one lane neither delays nor uses attempts of another.
/// </summary>
public enum JobLane
{
    /// <summary>Database-only jobs, and the finalization of exhausted jobs of every lane.</summary>
    Default,

    /// <summary>Email submissions; claimed only while the lane's gate is open.</summary>
    Email,
}
