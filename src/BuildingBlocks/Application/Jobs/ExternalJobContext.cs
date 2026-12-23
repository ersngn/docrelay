namespace DocRelay.BuildingBlocks.Application.Jobs;

/// <summary>The job an external step belongs to: identifiers and the attempt, nothing else.</summary>
/// <param name="JobId">The job.</param>
/// <param name="WorkspaceId">The entered, database-verified workspace.</param>
/// <param name="ResourceId">The module row the job works on.</param>
/// <param name="Attempt">The fenced attempt number (the marker's number).</param>
/// <param name="IsLastAttempt">No attempt is left after this one.</param>
public sealed record ExternalJobContext(Guid JobId, Guid WorkspaceId, Guid ResourceId, int Attempt, bool IsLastAttempt)
{
    /// <summary>Set only when the job is finalized without a result: the job's code (<c>attempts_exhausted</c>, <c>scope_mismatch</c>).</summary>
    public string? FinalizationCode { get; init; }
}
