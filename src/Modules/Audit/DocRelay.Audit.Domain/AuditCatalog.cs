namespace DocRelay.Audit.Domain;

/// <summary>Allow-listed outcomes (U01 design §5.1; Database Design naming).</summary>
public static class AuditOutcomes
{
    public const string Success = "success";
    public const string Denied = "denied";
    public const string Failure = "failure";

    public static bool IsKnown(string value) => value is Success or Denied or Failure;
}

/// <summary>Actor types of an audit row (the contract's <c>ActorType</c>). U01's producers are business users only.</summary>
public static class AuditActorTypes
{
    public const string User = "user";
}

/// <summary>One allow-listed action: its resource type, its outcomes and reason codes, and whether it is a legacy (pre-U01) code.</summary>
/// <param name="Legacy">A legacy code was emitted before <c>Outcome</c> existed; only for it does a null outcome mean <c>success</c>.</param>
public sealed record AuditActionRule(string Action, string ResourceType, bool Legacy, IReadOnlyDictionary<string, IReadOnlySet<string>> Outcomes);

/// <summary>Why an <c>AuditRequested</c> event cannot be recorded (U01 design §5.2 validation semantics, rules 3–9).</summary>
public enum AuditRejection
{
    None,
    UnsupportedVersion,
    MissingPayload,
    TenantMismatch,
    MissingActor,
    UnknownAction,
    MissingResource,
    MissingOccurredAt,
    OutcomeRequired,
    OutcomeNotAllowed,
    ReasonCodeNotAllowed,
}

/// <summary>
/// The U01 allow-list (design §5.2): every recordable (action, resource type) pair with its allowed outcomes and reason codes. The
/// 14 legacy codes are the actions emitted before U01 (§3.1); they are committed successes (§3.2), so for them alone a null
/// outcome is read as <c>success</c>. A later producer adds its codes, explicit outcomes, reason codes and TR/EN labels in its own PR.
/// Matching is exact and case-sensitive.
/// </summary>
public sealed class AuditCatalog
{
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> SuccessOnly =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal) { [AuditOutcomes.Success] = new HashSet<string>(StringComparer.Ordinal) };

    private readonly Dictionary<string, AuditActionRule> _rules;

    public AuditCatalog(IEnumerable<AuditActionRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _rules = rules.ToDictionary(static r => r.Action, StringComparer.Ordinal);
    }

    /// <summary>The production allow-list: the 14 legacy actions over 5 resource types, success only, no reason codes.</summary>
    public static AuditCatalog Default { get; } = new(LegacyRules());

    public IReadOnlyCollection<AuditActionRule> Rules => _rules.Values;

    public static IEnumerable<AuditActionRule> LegacyRules()
    {
        foreach (var (action, resource) in new (string, string)[]
                 {
                     ("workspace.created", "workspace"),
                     ("workspace.updated", "workspace"),
                     ("workspace.settings_updated", "workspace_settings"),
                     ("contact.created", "contact"),
                     ("contact.updated", "contact"),
                     ("contact.archived", "contact"),
                     ("contact.restored", "contact"),
                     ("template.created", "template"),
                     ("template.metadata_updated", "template"),
                     ("template.draft_created", "template-version"),
                     ("template.fields_replaced", "template-version"),
                     ("template.published", "template-version"),
                     ("template.archived", "template"),
                     ("template.duplicated", "template"),
                 })
        {
            yield return new AuditActionRule(action, resource, Legacy: true, SuccessOnly);
        }
    }

    public bool TryGet(string action, out AuditActionRule rule) => _rules.TryGetValue(action, out rule!);

    /// <summary>
    /// Rules 5, 8 and 9 for an action that already passed rules 1–4 and 6–7: the exact (action, resource type) pair, then the
    /// outcome (null only for legacy codes, else an allowed value), then the reason code (null for success, else allowed).
    /// Returns the effective outcome.
    /// </summary>
    public AuditRejection Check(string action, string resourceType, string? outcome, string? reasonCode, out string effectiveOutcome)
    {
        effectiveOutcome = AuditOutcomes.Success;
        if (!_rules.TryGetValue(action, out var rule) || !string.Equals(rule.ResourceType, resourceType, StringComparison.Ordinal))
        {
            return AuditRejection.UnknownAction;
        }

        if (outcome is null)
        {
            if (!rule.Legacy)
            {
                return AuditRejection.OutcomeRequired;
            }
        }
        else if (!AuditOutcomes.IsKnown(outcome) || !rule.Outcomes.ContainsKey(outcome))
        {
            return AuditRejection.OutcomeNotAllowed;
        }
        else
        {
            effectiveOutcome = outcome;
        }

        if (reasonCode is null)
        {
            return AuditRejection.None;
        }

        return effectiveOutcome != AuditOutcomes.Success && rule.Outcomes[effectiveOutcome].Contains(reasonCode)
            ? AuditRejection.None
            : AuditRejection.ReasonCodeNotAllowed;
    }
}
