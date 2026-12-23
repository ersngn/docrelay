using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>
/// Inserts a module's job and its dispatch pointer through the <b>enlisted</b> messaging context, in the current tenant unit of work
/// (ADR-016 Amendment A2). The lane and the attempts come from the declaration, never from the caller.
/// </summary>
internal sealed class JobScheduler(MessagingDbContext messaging, TenantUnitOfWork unitOfWork, IWorkspaceScope workspaceScope, JobTypeRegistry jobTypes, TimeProvider clock)
    : IJobScheduler
{
    public async Task<Guid> ScheduleAsync(ModuleJobType type, Guid resourceId, DateTimeOffset? availableAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (resourceId == Guid.Empty)
        {
            throw new ArgumentException("A resource id is required.", nameof(resourceId));
        }

        if (!jobTypes.IsDeclared(type))
        {
            throw new InvalidOperationException($"The job type {type.Name} is not declared in this host.");
        }

        if (!unitOfWork.IsActive)
        {
            throw new InvalidOperationException("A job is scheduled only inside the tenant unit of work of the business change.");
        }

        var workspaceId = workspaceScope.WorkspaceId ?? throw new InvalidOperationException("No workspace scope.");
        var now = clock.GetUtcNow();
        var jobId = Guid.CreateVersion7(now);
        await messaging.ExecuteInTenantTransactionAsync(async ct =>
        {
            messaging.Jobs.Add(Outbox.NewJob(jobId, workspaceId, type.Name, resourceId, $"{type.Name}:{resourceId:N}", "{}", now));
            await messaging.SaveChangesAsync(ct).ConfigureAwait(false);
            await Outbox.EnqueuePointerAsync(messaging, workspaceId, jobId, type.MaxAttempts, (availableAt ?? now).ToUniversalTime(), ct, type.Lane).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return jobId;
    }
}
