using DocRelay.BuildingBlocks.Application.Cqrs;

namespace DocRelay.Identity.Application.Accounts.VerifyEmail;

/// <summary>
/// VerifyEmail = account activation (ADR-015 Amendment A2): the single-use token plus the mailbox owner's initial
/// display name and password.
/// </summary>
public sealed record VerifyEmailCommand(string? Token, string? DisplayName, string? Password) : ICommand<Acknowledgement>, IPublicRequest
{
    public override string ToString() => $"{nameof(VerifyEmailCommand)} {{ values redacted }}";
}
