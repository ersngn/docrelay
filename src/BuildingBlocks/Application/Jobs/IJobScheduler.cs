namespace DocRelay.BuildingBlocks.Application.Jobs;

/// <summary>
/// Schedules a module's own job in the <b>current tenant unit of work</b> (ADR-016 Amendment A2): the job row and its dispatch
/// pointer commit or roll back with the business change. Insert-only: it dispatches nothing, calls nothing back and registers no
/// handler, which is why a port implementation may use it (ADR-019 Amendment A1). Without an active unit of work it fails closed.
/// </summary>
public interface IJobScheduler
{
    /// <summary>
    /// Inserts one job of <paramref name="type"/> for <paramref name="resourceId"/>. The idempotency key is
    /// <c>{type}:{resourceId:N}</c>, so a second job of the same type for the same resource violates the unique key.
    /// </summary>
    /// <param name="type">A declaration registered in this host; any other instance is refused.</param>
    /// <param name="resourceId">The module row the job works on; the job carries no other content.</param>
    /// <param name="availableAt">The earliest claim time; now when null.</param>
    /// <param name="cancellationToken">Cancels the inserts.</param>
    /// <returns>The job id.</returns>
    Task<Guid> ScheduleAsync(ModuleJobType type, Guid resourceId, DateTimeOffset? availableAt, CancellationToken cancellationToken);
}
