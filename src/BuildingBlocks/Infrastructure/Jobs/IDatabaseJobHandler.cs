using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>
/// The effect of a module's database-only job (ADR-016 Amendment A2), run inside <c>CompleteJob</c>'s unit of work under the job row
/// lock. It is bound to its declared type by registration, never by a name of its own, so the start-up check covers it completely. It
/// calls no provider.
/// </summary>
public interface IDatabaseJobHandler
{
    Task<Result<bool>> ApplyAsync(JobRow job, CancellationToken cancellationToken);
}
