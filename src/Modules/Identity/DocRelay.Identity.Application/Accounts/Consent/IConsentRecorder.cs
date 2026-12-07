namespace DocRelay.Identity.Application.Accounts.Consent;

/// <summary>
/// Stages the append-only consent records of an activation in the current control-plane transaction (ADR-015 Amendment
/// A5). The records are written with the activation or not at all. Only the activation use case calls this port.
/// </summary>
public interface IConsentRecorder
{
    void Record(ActivationConsent consent);
}
