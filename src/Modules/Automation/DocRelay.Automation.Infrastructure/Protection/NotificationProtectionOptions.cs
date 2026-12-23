namespace DocRelay.Automation.Infrastructure.Protection;

/// <summary>
/// The key ring of encrypted notification payloads (section <c>Automation:NotificationProtection</c>; N01 design §4.4). A ring of its own: not
/// Identity's outbound ring and not the API's session ring. API and Worker name the same existing directory. Production storage, encryption at rest,
/// lifetime and rotation of the keys are open deployment gates.
/// </summary>
public sealed class NotificationProtectionOptions
{
    public const string SectionName = "Automation:NotificationProtection";

    /// <summary>An absolute path to an existing directory. Without a usable one the API cannot queue and the Worker does not claim.</summary>
    public string? KeyDirectory { get; set; }

    /// <summary><c>true</c> on exactly one designated API instance (ADR-015 A8.5); anything else means no. The Worker never creates a key, whatever this
    /// says.</summary>
    public string? GenerateKeys { get; set; }

    internal bool MayGenerateKeys => bool.TryParse(GenerateKeys, out var allowed) && allowed;
}
