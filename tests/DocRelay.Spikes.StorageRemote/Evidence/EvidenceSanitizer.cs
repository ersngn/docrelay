using System.Net;
using System.Text.RegularExpressions;

namespace DocRelay.Spikes.StorageRemote.Evidence;

/// <summary>
/// H-10: last-line sanitizer for the few free-text evidence fields (reasons, remaining risk). Primary protection
/// is structural — evidence records hold only typed safe fields — and this sanitizer runs BEFORE anything is
/// written, never as a post-hoc redaction of a file. Text is percent-decoded first so encoded secrets are matched,
/// and <see cref="Sanitize"/> and <see cref="ContainsSensitive"/> share one rule set.
/// </summary>
public static partial class EvidenceSanitizer
{
    public const string Redacted = "[redacted]";

    /// <summary>Maximum free-text length; longer text is truncated after sanitization.</summary>
    public const int MaxLength = 300;

    private static readonly Regex[] Rules =
    [
        Url(), SchemeLessAwsHost(), SignedParameter(), AuthorizationHeader(), Bearer(), AccessKey(), Arn(), AccountId(),
        RunResourceName(), LongToken(), Email(), PercentEncoded(),
    ];

    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var s = Decode(text).Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        foreach (var rule in Rules)
        {
            s = rule.Replace(s, Redacted);
        }

        s = ControlCharacters().Replace(s, string.Empty).Trim();
        return s.Length <= MaxLength ? s : s[..MaxLength];
    }

    /// <summary>True if the text (raw or percent-decoded) still contains a pattern that must never reach evidence.</summary>
    public static bool ContainsSensitive(string? text) =>
        !string.IsNullOrEmpty(text) && Rules.Any(rule => rule.IsMatch(text) || rule.IsMatch(Decode(text)));

    private static string Decode(string text)
    {
        try
        {
            return WebUtility.UrlDecode(text) ?? text;
        }
        catch (ArgumentException)
        {
            return text;
        }
    }

    [GeneratedRegex(@"(?i)\b(?:https?|wss?|s3)://\S+")]
    private static partial Regex Url();

    [GeneratedRegex(@"(?i)\b[a-z0-9.-]+\.amazonaws\.com\S*")]
    private static partial Regex SchemeLessAwsHost();

    [GeneratedRegex(@"(?i)\b(?:X-Amz-[A-Za-z-]+|Signature|AWSAccessKeyId|Expires|x-id)=[^\s&""']*")]
    private static partial Regex SignedParameter();

    [GeneratedRegex(@"(?i)\b(?:authorization|cookie|set-cookie|x-amz-security-token|x-csrf-token)\s*[:=]\s*[^\r\n]*")]
    private static partial Regex AuthorizationHeader();

    [GeneratedRegex(@"(?i)\b(?:authorization\s+)?bearer\s+\S+")]
    private static partial Regex Bearer();

    [GeneratedRegex(@"\b(?:AKIA|ASIA|AROA|AIDA|ANPA|AGPA)[0-9A-Z]{12,}\b")]
    private static partial Regex AccessKey();

    [GeneratedRegex(@"\barn:aws[a-z-]*:[^\s""',;]*")]
    private static partial Regex Arn();

    [GeneratedRegex(@"(?<![0-9])[0-9]{4}-?[0-9]{4}-?[0-9]{4}(?![0-9])")]
    private static partial Regex AccountId();

    [GeneratedRegex(@"(?i)\b(?:drtest-[a-z0-9-]+|stop-probe/\S+|rv27-control/\S+|exports/\S+|ws/\S+)")]
    private static partial Regex RunResourceName();

    [GeneratedRegex(@"[A-Za-z0-9+/=_-]{32,}")]
    private static partial Regex LongToken();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    [GeneratedRegex(@"(?:%[0-9A-Fa-f]{2})")]
    private static partial Regex PercentEncoded();

    [GeneratedRegex(@"[\p{Cc}\p{Cf}]")]
    private static partial Regex ControlCharacters();
}
