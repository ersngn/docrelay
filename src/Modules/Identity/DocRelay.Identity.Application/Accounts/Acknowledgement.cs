namespace DocRelay.Identity.Application.Accounts;

/// <summary>
/// The single generic acknowledgement of Register and ResendVerification (and VerifyEmail's success): it never reveals
/// whether an account exists, is pending or confirmed, or whether a message was queued.
/// </summary>
public sealed class Acknowledgement
{
    public static Acknowledgement Instance { get; } = new();

    private Acknowledgement()
    {
    }
}
