namespace DocRelay.Workspaces.Application.Bootstrap;

/// <summary>
/// Bootstrap limits (owner decisions D-7, D-8). The lease must cover the tenant plane's worst case from the phase A commit to
/// the end of phase B (pinned <c>transaction_timeout</c> plus the worst-case commit wait); a test asserts it against the
/// pinned limits. The registry primary key remains the final arbiter whatever the lease.
/// </summary>
public sealed class WorkspaceBootstrapOptions
{
    public const string SectionName = "Workspaces:Bootstrap";

    /// <summary>The approved lease (D-8); configuration may lengthen it, never shorten it (a test pins it above the worst case).</summary>
    public static readonly TimeSpan MinimumLeaseDuration = TimeSpan.FromSeconds(120);

    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(120);

    public TimeSpan ReplayWindow { get; set; } = TimeSpan.FromHours(24);

    /// <summary>New reservations per user per rolling <see cref="ReplayWindow"/> (replays and takeovers do not count).</summary>
    public int MaxReservationsPerWindow { get; set; } = 10;

    /// <summary>What a retryable 409 <c>OPERATION_IN_PROGRESS</c> tells the client to wait.</summary>
    public TimeSpan InProgressRetryAfter { get; set; } = TimeSpan.FromSeconds(2);
}
