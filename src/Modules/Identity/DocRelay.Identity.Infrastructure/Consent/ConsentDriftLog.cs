using DocRelay.Identity.Application.Accounts.Consent;
using Microsoft.Extensions.Logging;

namespace DocRelay.Identity.Infrastructure.Consent;

/// <summary>The value-free warning of <see cref="IConsentDriftLog"/>, with a stable event id for alerting.</summary>
public sealed partial class ConsentDriftLog(ILogger<ConsentDriftLog> logger) : IConsentDriftLog
{
    public const int RefusedVersionEventId = 42001;

    public void RefusedVersion(string document) => LogRefusedVersion(logger, document);

    [LoggerMessage(EventId = RefusedVersionEventId, Level = LogLevel.Warning,
        Message = "An account completion was refused: its {Document} version is not the published one. Many of these with no successful activation can indicate that the portal and the API publish different versions.")]
    private static partial void LogRefusedVersion(ILogger logger, string document);
}
