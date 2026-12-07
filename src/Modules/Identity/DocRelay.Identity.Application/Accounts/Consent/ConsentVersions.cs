namespace DocRelay.Identity.Application.Accounts.Consent;

/// <summary>
/// The published document versions at one moment (ADR-015 Amendment A5). A missing terms version means activation is
/// closed; a missing marketing version means marketing consent cannot be granted.
/// </summary>
public sealed record ConsentVersions(string? Terms, string? Marketing);

/// <summary>Reads the published versions. Each call is one consistent snapshot; a use case reads it once.</summary>
public interface IConsentPolicy
{
    ConsentVersions Current { get; }
}
