namespace DocRelay.Identity.Infrastructure.Outbound;

/// <summary>The encrypted content of a verification message: the raw token and the account it belongs to. Never printed.</summary>
public sealed record OutboundPayload(string Token, Guid UserId)
{
    public override string ToString() => $"{nameof(OutboundPayload)} {{ redacted }}";
}
