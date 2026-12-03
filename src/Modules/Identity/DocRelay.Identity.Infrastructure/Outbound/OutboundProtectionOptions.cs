namespace DocRelay.Identity.Infrastructure.Outbound;

/// <summary>
/// The Data Protection key ring for encrypted outbound payloads (owner decision D9; section
/// <c>Identity:OutboundProtection</c>). Development: an explicitly configured persisted directory outside the
/// repository. Production storage, key encryption at rest, rotation and API/Worker sharing are deployment gates; there
/// is no ephemeral fallback, and without a directory every operation that would write a payload fails closed (503).
/// </summary>
public sealed class OutboundProtectionOptions
{
    public const string SectionName = "Identity:OutboundProtection";

    public string? KeyDirectory { get; set; }
}
