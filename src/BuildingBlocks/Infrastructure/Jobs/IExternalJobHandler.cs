using DocRelay.BuildingBlocks.Application.Jobs;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>
/// The tenant side of a job type with an external step (ADR-016 §5, Amendment A2): the module's own rows. Both methods run under the
/// job row lock, in the unit of work of the command that calls them, and never call a provider.
/// </summary>
public interface IExternalJobHandler
{
    /// <summary>
    /// Decides about the attempt. To send, it writes a durable marker for <see cref="ExternalJobContext.Attempt"/> and returns the
    /// input; the marker says "handed to the provider call". It returns <see cref="ExternalStepResult.Unknown"/> without a new marker
    /// when an earlier marker, or this attempt's own, is still open.
    /// </summary>
    Task<ExternalStepPreparation> PrepareAsync(ExternalJobContext job, CancellationToken cancellationToken);

    /// <summary>
    /// Records <paramref name="result"/> and returns the <b>effective</b> result, which decides the job's status. A result of attempt
    /// N closes only the marker of N; an open marker of an earlier attempt makes the effective result
    /// <see cref="ExternalStepResult.Unknown"/>. Without a result (finalization, <see cref="ExternalJobContext.FinalizationCode"/> is
    /// set) it closes any open marker as unknown; it then reads no payload, uses no key and updates by id only, so it cannot be
    /// poisoned by content (ADR-016 §4.2).
    /// <para>Three rules the runtime depends on:</para>
    /// <list type="bullet">
    /// <item>An <see cref="ExternalStepResult.Accepted"/> or <see cref="ExternalStepResult.Unknown"/> result never becomes
    /// <see cref="ExternalStepResultKind.NotAccepted"/>: the runtime refuses that recording and rolls it back.</item>
    /// <item>A row that is already final is not changed, and its stored reason is returned: <c>Refused(code, jobErrorCode)</c> or
    /// <see cref="ExternalStepResult.Unknown"/> (or <see cref="ExternalStepResult.Accepted"/> for a sent one). The job then ends with
    /// that reason; in finalization only an exhausted job takes it, and only a refused or unknown one.</item>
    /// <item>A minimum retry delay belongs to the result of the step or of <see cref="PrepareAsync"/>, because the runtime secures it before
    /// it records. The effective result never asks for a longer one: the runtime refuses that recording too.</item>
    /// </list>
    /// </summary>
    Task<ExternalStepResult> RecordAsync(ExternalJobContext job, ExternalStepResult? result, CancellationToken cancellationToken);
}
