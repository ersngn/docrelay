namespace DocRelay.Identity.Application.Verification;

/// <summary>Whether the deployment's verification keys and payload key ring are usable (otherwise 503, fail closed).</summary>
public interface IVerificationReadiness
{
    bool CanIssueVerification { get; }

    bool CanVerify { get; }
}
