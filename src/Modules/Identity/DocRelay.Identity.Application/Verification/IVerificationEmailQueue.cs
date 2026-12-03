namespace DocRelay.Identity.Application.Verification;

/// <summary>Stages a verification email in the transactional outbound queue (delivered by the future I01-T04 relay).</summary>
public interface IVerificationEmailQueue
{
    void Enqueue(VerificationEmail email);
}
