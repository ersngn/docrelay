using DocRelay.Workspaces.Application;
using Microsoft.Extensions.Logging;

namespace DocRelay.Workspaces.Infrastructure.Bootstrap;

/// <summary>Identifier-only bootstrap diagnostics with stable event ids (no names, keys, tokens, hashes or emails).</summary>
internal sealed partial class WorkspaceBootstrapLog(ILogger<WorkspaceBootstrapLog> logger) : IWorkspaceBootstrapLog
{
    public void CompletionFenceMissed(Guid reservationId) => LogFenceMissed(logger, reservationId);

    public void CompletionFailed(Guid reservationId, string errorType) => LogCompletionFailed(logger, reservationId, errorType);

    public void CreationRaceLost(Guid workspaceId) => LogRaceLost(logger, workspaceId);

    [LoggerMessage(EventId = 45001, Level = LogLevel.Information, Message = "Workspace reservation {ReservationId} was not completed by its creator: the lease fence no longer matched")]
    private static partial void LogFenceMissed(ILogger logger, Guid reservationId);

    [LoggerMessage(EventId = 45002, Level = LogLevel.Warning, Message = "Workspace reservation {ReservationId} could not be marked completed ({ErrorType}); a same-key retry repairs it")]
    private static partial void LogCompletionFailed(ILogger logger, Guid reservationId, string errorType);

    [LoggerMessage(EventId = 45003, Level = LogLevel.Information, Message = "Workspace {WorkspaceId} was already created by another attempt of the same reservation")]
    private static partial void LogRaceLost(ILogger logger, Guid workspaceId);
}
