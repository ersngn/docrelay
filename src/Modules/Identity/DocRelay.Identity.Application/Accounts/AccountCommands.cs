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
/// Register (POST /auth/register), email-first (ADR-015 Amendment A2): only the email address and the resolved
/// application locale. No password or profile is accepted here, so whoever starts a registration can never choose the
/// credentials of the account; the mailbox owner sets them at verification. Public: no actor, no workspace. Values are
/// never printed by <see cref="ToString"/>.
/// </summary>
public sealed class RegisterCommand(string? email, string? locale) : ICommand<Acknowledgement>, IPublicRequest
{
    public string? Email { get; } = email;

    /// <summary>The resolved application locale (from the F05 negotiation), not a user-entered field.</summary>
    public string? Locale { get; } = locale;

    public override string ToString() => $"{nameof(RegisterCommand)} {{ values redacted }}";
}

/// <summary>
/// VerifyEmail (POST /auth/email/verify): the mailbox owner proves control with the single-use token and, in the same
/// step, sets the account's initial password and display name (activation). No sign-in. Values are never printed.
/// </summary>
public sealed class VerifyEmailCommand(string? token, string? displayName, string? password) : ICommand<Acknowledgement>, IPublicRequest
{
    public string? Token { get; } = token;

    public string? DisplayName { get; } = displayName;

    public string? Password { get; } = password;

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
