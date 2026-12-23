using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>What the job commands share for types with an external step (Amendment A2).</summary>
internal static class ExternalJobs
{
    /// <summary>The module handler of a type with an external step, from the command's scope; null for a database-only type.</summary>
    public static IExternalJobHandler? HandlerOf(JobTypeRegistry jobTypes, IServiceProvider services, string jobType) =>
        jobTypes.ExternalHandlerOf(jobType) is { } registration
            ? (IExternalJobHandler)services.GetRequiredService(registration.HandlerType)
            : null;

    public static ExternalJobContext ContextOf(ClaimedPointer pointer, LockedJob job, IWorkspaceScope scope) =>
        new(pointer.JobId, scope.WorkspaceId ?? throw new InvalidOperationException("No workspace scope."), job.ResourceId, pointer.Attempt, pointer.IsLastAttempt);

    /// <summary>The job status and code that an effective result requires (design N01 §4.5, results table).</summary>
    public static (JobStatus Status, string? ErrorCode) JobStateOf(ExternalStepResult effective, bool isLastAttempt) => effective.Kind switch
    {
        ExternalStepResultKind.Accepted => (JobStatus.Succeeded, null),
        ExternalStepResultKind.NotAccepted when isLastAttempt => (JobStatus.Dead, JobErrorCodes.AttemptsExhausted),
        ExternalStepResultKind.NotAccepted => (JobStatus.Failed, JobErrorCodes.HandlerFailed),
        ExternalStepResultKind.Refused => (JobStatus.Dead, effective.JobErrorCode),
        _ => (JobStatus.Dead, JobErrorCodes.OutcomeUnknown),
    };
}
