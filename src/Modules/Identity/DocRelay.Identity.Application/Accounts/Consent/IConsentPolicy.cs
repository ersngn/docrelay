namespace DocRelay.Identity.Application.Accounts.Consent;

/// <summary>Reads the published versions. Each call is one consistent snapshot; a use case reads it once.</summary>
public interface IConsentPolicy
{
    ConsentVersions Current { get; }
}
