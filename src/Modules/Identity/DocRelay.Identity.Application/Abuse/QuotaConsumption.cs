namespace DocRelay.Identity.Application.Abuse;

/// <summary>The state of a client's fixed window after consuming one permit, by the database clock.</summary>
public sealed record QuotaConsumption(int PermitsUsed, DateTimeOffset WindowEndsAt, DateTimeOffset Now);
