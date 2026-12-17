using DocRelay.Templates.Domain.RequirementFields;

namespace DocRelay.Templates.Domain.Templates;

/// <summary>
/// The template metadata text policy (OD-T02-14, accepted 2026-12-14): ADR-020 C-6 applied by analogy, through the C-6
/// primitives that only the codec and Templates.Domain may call (T01 I-12b). <c>name</c> is single-line text like a field
/// <c>label</c> (1–160 code points, NUL invalid, received and canonical lengths checked, W-trimmed, NFC, no control or line
/// and paragraph separators); <c>description</c> is multi-line text like a field <c>helpText</c> (0–2000 code points, CR and
/// CRLF become LF, W-trimmed, NFC, controls other than LF and TAB invalid). The contract limits coincide with those
/// members; no other field rule is copied and nothing here applies to other APIs.
/// </summary>
public static class TemplateMetadataPolicy
{
    public const int NameMaxCodePoints = 160;
    public const int DescriptionMaxCodePoints = 2000;

    /// <summary>The canonical name, or the violation of the first failing step.</summary>
    public static FieldViolation CheckName(string received, out string canonical) =>
        RequirementFieldRules.CheckText(TextMember.Label, received, out canonical);

    /// <summary>
    /// The canonical description, or the violation. An empty canonical description (received <c>""</c> or whitespace only)
    /// clears it: it is stored and emitted as omitted, exactly like an absent description (design §6.7, R3-4).
    /// </summary>
    public static FieldViolation CheckDescription(string received, out string canonical) =>
        RequirementFieldRules.CheckText(TextMember.HelpText, received, out canonical);

    /// <summary>The <c>listTemplates</c> search term: 1–160 code points (openapi.yaml), matched as received.</summary>
    public static bool IsSearchTermWithinLimits(string term) =>
        term is { Length: > 0 } && RequirementFieldRules.CodePoints(term) <= NameMaxCodePoints;
}
