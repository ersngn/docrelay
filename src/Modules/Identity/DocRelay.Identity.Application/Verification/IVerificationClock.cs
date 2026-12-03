namespace DocRelay.Identity.Application.Verification;

/// <summary>
/// The single time authority of persisted verification state (CR-I01-02): the database clock, read inside the active
/// transaction after the row locks it depends on, at whole-millisecond precision.
/// </summary>
public interface IVerificationClock
{
    Task<DateTimeOffset> UtcNowAsync(CancellationToken cancellationToken);
}
