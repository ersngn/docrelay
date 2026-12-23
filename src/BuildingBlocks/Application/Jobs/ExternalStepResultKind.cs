namespace DocRelay.BuildingBlocks.Application.Jobs;

/// <summary>What is known about one external step (ADR-016 Amendment A2).</summary>
public enum ExternalStepResultKind
{
    /// <summary>The provider may have accepted the request, and that cannot be known. Never repeated automatically.</summary>
    Unknown,

    /// <summary>The provider confirmed acceptance. Acceptance is not delivery.</summary>
    Accepted,

    /// <summary>Definitely not accepted; a later attempt may succeed.</summary>
    NotAccepted,

    /// <summary>Definite and final: refused by the provider, or not sendable at all.</summary>
    Refused,
}
