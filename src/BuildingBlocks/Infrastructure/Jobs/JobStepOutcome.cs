namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>How the orchestrator left one claimed pointer.</summary>
public enum JobStepOutcome
{
    Succeeded,
    Retried,
    Dead,

    /// <summary>The job was already final; only the pointer was completed.</summary>
    Reconciled,

    /// <summary>Nothing was recorded; the lease expires and the pointer is claimed again.</summary>
    Abandoned,
}
