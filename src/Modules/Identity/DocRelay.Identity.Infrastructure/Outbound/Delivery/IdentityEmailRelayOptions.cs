using System.Net;
using DocRelay.BuildingBlocks.Infrastructure.Email;

namespace DocRelay.Identity.Infrastructure.Outbound.Delivery;

/// <summary>
/// The Worker's Identity email relay (section <c>Identity:EmailDelivery</c>; ADR-015 Amendment A7, owner decision D4).
/// Defaults are the approved values. <see cref="Problems"/> names invalid settings (never values); an invalid relay
/// configuration keeps the relay not ready instead of stopping the Worker.
/// </summary>
public sealed class IdentityEmailRelayOptions
{
    public const string SectionName = "Identity:EmailDelivery";

    /// <summary>
    /// Worst case of one mailer statement with the pinned limits: pool wait 5 s, physical connect and role check 5 s,
    /// command timeout 20 s, cancel connection 5 s and its retry 5 s, cancellation wait 2 s.
    /// </summary>
    public static readonly TimeSpan StatementWorstCase = TimeSpan.FromSeconds(42);

    /// <summary>
    /// What the relay reserves after submission for the finish statement; always <see cref="StatementWorstCase"/> in a
    /// host (not bindable). Tests shorten it to exercise short leases.
    /// </summary>
    internal TimeSpan StatementAllowance { get; init; } = StatementWorstCase;

    /// <summary>The portal's public origin (scheme, host, port): the only base of verification links.</summary>
    public string? PortalOrigin { get; set; }

    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>The whole SMTP submission of one message (connect, TLS, authentication, send).</summary>
    public TimeSpan SubmissionBudget { get; set; } = TimeSpan.FromSeconds(25);

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    public int MaxMessagesPerCycle { get; set; } = 20;

    public int SweepBatch { get; set; } = 20;

    public TimeSpan MinimumRemainingValidity { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan RetryBase { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan RetryCap { get; set; } = TimeSpan.FromHours(2);

    public TimeSpan UnavailablePause { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan UnavailablePauseCap { get; set; } = TimeSpan.FromMinutes(15);

    public TimeSpan KeyRingCheckInterval { get; set; } = TimeSpan.FromMinutes(1);

    public IReadOnlyList<string> Problems(string environmentName)
    {
        var problems = new List<string>();
        if (ParsePortalOrigin(PortalOrigin, environmentName) is null)
        {
            problems.Add(nameof(PortalOrigin));
        }

        if (SubmissionBudget < TimeSpan.FromSeconds(5) || SubmissionBudget > TimeSpan.FromMinutes(2))
        {
            problems.Add(nameof(SubmissionBudget));
        }

        if (Lease < SubmissionBudget + (2 * StatementWorstCase) + TimeSpan.FromSeconds(30) || Lease > TimeSpan.FromMinutes(30))
        {
            problems.Add(nameof(Lease));
        }

        if (PollInterval <= TimeSpan.Zero || PollInterval > TimeSpan.FromMinutes(5))
        {
            problems.Add(nameof(PollInterval));
        }

        if (MaxMessagesPerCycle is < 1 or > 1000 || SweepBatch is < 1 or > 1000)
        {
            problems.Add(MaxMessagesPerCycle is < 1 or > 1000 ? nameof(MaxMessagesPerCycle) : nameof(SweepBatch));
        }

        if (MinimumRemainingValidity < TimeSpan.Zero || MinimumRemainingValidity > TimeSpan.FromHours(1))
        {
            problems.Add(nameof(MinimumRemainingValidity));
        }

        if (RetryBase <= TimeSpan.Zero || RetryCap < RetryBase)
        {
            problems.Add(nameof(RetryCap));
        }

        if (UnavailablePause <= TimeSpan.Zero || UnavailablePauseCap < UnavailablePause)
        {
            problems.Add(nameof(UnavailablePauseCap));
        }

        if (KeyRingCheckInterval <= TimeSpan.Zero)
        {
            problems.Add(nameof(KeyRingCheckInterval));
        }

        return problems;
    }

    /// <summary>
    /// An origin only (no path, query, fragment or credentials). https everywhere; http only for a loopback IP address in
    /// Development or Testing (owner disposition, ADR-015 A7.5). Unknown and empty environment names require https.
    /// </summary>
    public static Uri? ParsePortalOrigin(string? value, string environmentName)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.GetLeftPart(UriPartial.Authority) + "/" != uri.AbsoluteUri
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        var loopback = IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
        return uri.Scheme == Uri.UriSchemeHttps
               || (uri.Scheme == Uri.UriSchemeHttp && loopback && SmtpOptions.IsLocalEnvironment(environmentName))
            ? uri
            : null;
    }
}
