using DocRelay.BuildingBlocks.Application.Results;

namespace DocRelay.Identity.Application.Accounts;

/// <summary>The stable account errors (RFC 9457 codes via the shared problem catalog; TR/EN text in resources).</summary>
public static class AccountErrors
{
    /// <summary>503 before any account lookup when verification cannot be issued or checked (keys, key ring).</summary>
    public static Error Unavailable { get; } = new(ErrorCodes.ServiceUnavailable);

    /// <summary>
    /// The one safe error for every invalid, expired, replayed, wrong-purpose or unknown-account token (owner decision
    /// D3): 400 VALIDATION_FAILED, field <c>token</c>, code INVALID. It reveals neither the token state nor the account.
    /// </summary>
    public static Error InvalidToken { get; } = Error.Validation([new FieldError("token", FieldErrorCodes.Invalid)]);
}
