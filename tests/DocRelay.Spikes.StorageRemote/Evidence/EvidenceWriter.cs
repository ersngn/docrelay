using System.Text.Json;
using System.Text.RegularExpressions;
using DocRelay.Spikes.StorageRemote.Results;

namespace DocRelay.Spikes.StorageRemote.Evidence;

/// <summary>Evidence classes of runbook Appendix B. Fakes and offline tests never produce
/// <see cref="VerifiedRemoteSynthetic"/>.</summary>
public enum EvidenceClass
{
    VerifiedRemoteSynthetic,
    CharacterizedLimitation,
    Failed,
    NotTested,
    Blocked,
    Inconclusive,
    DeniedCauseUnproven,
    SimulatedPolicyEvaluation,
    HumanApprovalRequired,

    /// <summary>A pass observed against an in-memory fake: exercises harness logic only, never provider evidence.</summary>
    OfflineFakeOnly,
}

/// <summary>
/// One allowlisted evidence record (H-10). Only these typed fields exist; raw SDK objects, requests, responses,
/// exceptions, URLs and identifiers other than safe aliases cannot be represented.
/// </summary>
public sealed record EvidenceRecord(
    string RunId,
    string CaseId,
    string CommitSha,
    string Phase,
    string IdentityAlias,
    string Expected,
    CaseStatus Outcome,
    EvidenceClass Class,
    int? HttpStatus,
    string? ErrorCode,
    DenyDetail Detail,
    string PositiveControl,
    int? VersionCount,
    string? IntegrityResult,
    long DurationMilliseconds,
    long PutClassRequests,
    long GetClassRequests,
    long UploadedBytes,
    long DownloadedBytes,
    string ManifestSha256,
    string Reason,
    bool FromRealProvider);

/// <summary>Writes evidence as JSON lines with a fixed member order. Every field is validated or sanitized before
/// serialization; nothing is written first and redacted afterwards.</summary>
public sealed partial class EvidenceWriter(TextWriter output)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    [GeneratedRegex("^(?:d01-[0-9]{8}-[0-9a-f]{4}|offline-test)$")]
    private static partial Regex RunIdPattern();

    [GeneratedRegex("^(?:RV|SB|X|G)-[0-9]{2}[a-z]?(?:\\.[0-9a-z]+)?$|^STOP-PROBE$|^RUN-SUMMARY$")]
    private static partial Regex CaseIdPattern();

    [GeneratedRegex("^[0-9a-f]{7,40}$|^unknown$")]
    private static partial Regex CommitPattern();

    [GeneratedRegex("^[a-z-]{2,20}$")]
    private static partial Regex AliasPattern();

    [GeneratedRegex("^[0-9a-f]{64}$|^none$")]
    private static partial Regex HashPattern();

    public void Write(EvidenceRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Class == EvidenceClass.VerifiedRemoteSynthetic && (record.RunId == "offline-test" || !record.FromRealProvider))
        {
            throw new InvalidOperationException("offline or fake results can never be recorded as remote evidence");
        }

        var safe = record with
        {
            RunId = Checked(record.RunId, RunIdPattern()),
            CaseId = Checked(record.CaseId, CaseIdPattern()),
            CommitSha = Checked(record.CommitSha, CommitPattern()),
            Phase = record.Phase == "phase-1" ? record.Phase : EvidenceSanitizer.Redacted,
            IdentityAlias = Checked(record.IdentityAlias, AliasPattern()),
            Expected = EvidenceSanitizer.Sanitize(record.Expected),
            ErrorCode = record.ErrorCode is null ? null : ErrorCodes.Normalize(record.ErrorCode),
            PositiveControl = EvidenceSanitizer.Sanitize(record.PositiveControl),
            IntegrityResult = record.IntegrityResult is "match" or "mismatch" or "not-applicable" ? record.IntegrityResult : null,
            ManifestSha256 = Checked(record.ManifestSha256, HashPattern()),
            Reason = EvidenceSanitizer.Sanitize(record.Reason),
        };
        output.WriteLine(JsonSerializer.Serialize(safe, Json));
    }

    private static string Checked(string value, Regex pattern) =>
        value is not null && pattern.IsMatch(value) ? value : EvidenceSanitizer.Redacted;
}
