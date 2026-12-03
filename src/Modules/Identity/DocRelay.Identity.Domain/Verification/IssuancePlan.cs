namespace DocRelay.Identity.Domain.Verification;

/// <summary>
/// The times of a new issuance: issue time, expiry (whole milliseconds) and the rolling-window history that the new
/// token state records (the issuances still inside the window, plus this one).
/// </summary>
public sealed record IssuancePlan(DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, IReadOnlyList<DateTimeOffset> Issuances);
