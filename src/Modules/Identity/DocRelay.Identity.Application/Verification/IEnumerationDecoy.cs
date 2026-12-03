namespace DocRelay.Identity.Application.Verification;

/// <summary>
/// Work comparable to issuing and encrypting a token, done and discarded on paths that issue nothing. It narrows an
/// obvious timing difference; it is not a constant-time guarantee and adds no delay.
/// </summary>
public interface IEnumerationDecoy
{
    void Run();
}
