namespace DocRelay.BuildingBlocks.Application.Jobs;

/// <summary>
/// What a module decided while preparing an attempt: send this input (its attempt marker is written in the same transaction), or end
/// the attempt with a result and without a provider call, or the job cannot run at all.
/// </summary>
public sealed class ExternalStepPreparation
{
    private ExternalStepPreparation(ExternalStepInput? input, ExternalStepResult? result)
    {
        Input = input;
        Result = result;
    }

    /// <summary>The job's resource does not exist in this workspace: finalized as <c>scope_mismatch</c>.</summary>
    public static ExternalStepPreparation CannotRun { get; } = new(null, null);

    public ExternalStepInput? Input { get; }

    public ExternalStepResult? Result { get; }

    /// <summary>The marker of this attempt is written; call the provider once after the commit.</summary>
    public static ExternalStepPreparation Proceed(ExternalStepInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return new ExternalStepPreparation(input, null);
    }

    /// <summary>No marker was written and the provider is not called; the result is recorded like any other.</summary>
    public static ExternalStepPreparation End(ExternalStepResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new ExternalStepPreparation(null, result);
    }
}
