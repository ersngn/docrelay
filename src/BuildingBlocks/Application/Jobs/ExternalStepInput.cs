namespace DocRelay.BuildingBlocks.Application.Jobs;

/// <summary>
/// The in-memory input of one external step, built by the module while it prepares the attempt (ADR-016 Amendment A2). It can hold
/// an address, a link or message content: it is handed to the executor once and is never stored, serialized or logged. A class, not
/// a record, with a sealed text form, so no derived type can print its content.
/// </summary>
public abstract class ExternalStepInput
{
    public sealed override string ToString() => "external step input { redacted }";
}
