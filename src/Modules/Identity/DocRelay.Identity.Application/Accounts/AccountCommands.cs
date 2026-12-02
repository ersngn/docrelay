using DocRelay.BuildingBlocks.Application.Cqrs;

namespace DocRelay.Identity.Application.Accounts;

/// <summary>
/// The generic, enumeration-safe outcome of Register and ResendVerification (and the success marker of VerifyEmail).
/// It never carries an account id, token, existence or confirmation state.
/// </summary>
public sealed class Acknowledgement
{
    public static Acknowledgement Instance { get; } = new();

    private Acknowledgement()
    {
    }
}

/// <summary>
/// Register (POST /auth/register). Public: there is no actor and no workspace. The values are not printed by
/// <see cref="ToString"/>, so a logged command can never leak the email address or the password.
/// </summary>
public sealed class RegisterCommand(string? email, string? password, string? displayName, string? locale) : ICommand<Acknowledgement>, IPublicRequest
{
    public string? Email { get; } = email;

    public string? Password { get; } = password;

    public string? DisplayName { get; } = displayName;

    public string? Locale { get; } = locale;

    public override string ToString() => $"{nameof(RegisterCommand)} {{ values redacted }}";
}

/// <summary>VerifyEmail (POST /auth/email/verify): consumes a single-use verification token. Values are never printed.</summary>
public sealed class VerifyEmailCommand(string? token) : ICommand<Acknowledgement>, IPublicRequest
{
    public string? Token { get; } = token;

    public override string ToString() => $"{nameof(VerifyEmailCommand)} {{ values redacted }}";
}

/// <summary>ResendVerification (POST /auth/email/resend). Values are never printed.</summary>
public sealed class ResendVerificationCommand(string? email, string? locale) : ICommand<Acknowledgement>, IPublicRequest
{
    public string? Email { get; } = email;

    /// <summary>Optional email locale; when absent, the account's persisted locale is used.</summary>
    public string? Locale { get; } = locale;

    public override string ToString() => $"{nameof(ResendVerificationCommand)} {{ values redacted }}";
}
