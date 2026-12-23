namespace DocRelay.BuildingBlocks.Application.Jobs;

public enum PrepareExternalStepStatus
{
    /// <summary>The marker is part of this transaction; after its commit the provider is called once.</summary>
    Ready,

    /// <summary>No provider call; the result is recorded.</summary>
    Ended,

    /// <summary>The job's resource does not exist in this workspace.</summary>
    CannotRun,

    AlreadyTerminal,
    Superseded,
}
