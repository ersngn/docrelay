using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Sessions;

/// <summary>
/// Business session lifetimes (section <c>Identity:Sessions</c>; owner decision Q4, ADR-015 A8.1): idle 30 minutes,
/// absolute 8 hours. Remember-me changes only cookie persistence, never these limits; activity never extends the
/// absolute lifetime.
/// </summary>
public sealed class SessionOptions
{
    public const string SectionName = "Identity:Sessions";

    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(30);

    public TimeSpan AbsoluteLifetime { get; set; } = TimeSpan.FromHours(8);

    /// <summary>How stale <c>last_seen_at</c> may get before a request refreshes it (a session can only expire earlier).</summary>
    public TimeSpan LastSeenRefresh { get; set; } = TimeSpan.FromMinutes(1);
}

internal sealed class SessionOptionsValidator : IValidateOptions<SessionOptions>
{
    public ValidateOptionsResult Validate(string? name, SessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.IdleTimeout < TimeSpan.FromMinutes(1) || options.IdleTimeout > options.AbsoluteLifetime)
        {
            failures.Add($"{SessionOptions.SectionName}:{nameof(SessionOptions.IdleTimeout)} must be at least one minute and at most the absolute lifetime.");
        }

        if (options.AbsoluteLifetime > TimeSpan.FromHours(24))
        {
            failures.Add($"{SessionOptions.SectionName}:{nameof(SessionOptions.AbsoluteLifetime)} must not exceed 24 hours.");
        }

        if (options.LastSeenRefresh <= TimeSpan.Zero || options.LastSeenRefresh >= options.IdleTimeout)
        {
            failures.Add($"{SessionOptions.SectionName}:{nameof(SessionOptions.LastSeenRefresh)} must be positive and below the idle timeout.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
