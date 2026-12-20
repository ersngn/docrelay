namespace DocRelay.Identity.Domain.Mfa;

/// <summary>Whether a step-up action is bound to a resource (I04 design §5.10 step 2a).</summary>
public enum StepUpResource
{
    Forbidden = 1,
    Required = 2,
}

/// <summary>One action of the closed step-up table: its wire name, whether a second factor is proven at step-up (when the
/// account has MFA) and its resource rule.</summary>
public sealed record StepUpActionRule(string Name, bool FactorAtStepUp, StepUpResource Resource);

/// <summary>
/// The closed server-side table of step-up actions (I04 design §5.10, CR-I04-01). A resource-scoped action always
/// requires its resource; an omitted resource is never a wildcard. <c>mfa.disable</c> takes no factor at step-up: its own
/// request carries the second factor (option A, OD-I04-4). Later stories add their actions here with their own contract
/// change record and the SU-OB obligation.
/// </summary>
public sealed class StepUpActions
{
    public const string MfaSetup = "mfa.setup";
    public const string MfaDisable = "mfa.disable";

    private readonly Dictionary<string, StepUpActionRule> _rules;

    public StepUpActions(IEnumerable<StepUpActionRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _rules = rules.ToDictionary(static r => r.Name, StringComparer.Ordinal);
    }

    /// <summary>The production table.</summary>
    public static StepUpActions Default { get; } = new(
    [
        new(MfaSetup, FactorAtStepUp: true, StepUpResource.Forbidden),
        new(MfaDisable, FactorAtStepUp: false, StepUpResource.Forbidden),
    ]);

    public IReadOnlyCollection<string> Names => _rules.Keys;

    public StepUpActionRule? Find(string? name) => name is not null && _rules.TryGetValue(name, out var rule) ? rule : null;

    /// <summary>True when the resource matches the action's rule: present exactly when required.</summary>
    public static bool ResourceAllowed(StepUpActionRule rule, Guid? resourceId)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return rule.Resource == StepUpResource.Required ? resourceId is { } id && id != Guid.Empty : resourceId is null;
    }
}
