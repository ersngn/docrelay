namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>Backpressure of a gated lane (Amendment A2; owner decision OD-N01-8).</summary>
public sealed class JobLaneOptions
{
    /// <summary>The first pause; it doubles up to <see cref="PauseCap"/> until the provider answers again.</summary>
    public TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan PauseCap { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Different jobs whose provider call ended unknown, without a definite answer in between, before the lane pauses.</summary>
    public int UncertainLimit { get; set; } = 3;
}
