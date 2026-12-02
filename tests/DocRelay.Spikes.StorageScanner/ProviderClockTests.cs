using DocRelay.Spikes.StorageScanner.Fixtures;

namespace DocRelay.Spikes.StorageScanner;

/// <summary>The provider-clock helper used by the expiry tests: offline cases plus one live measurement.</summary>
public sealed class ProviderClockTests(SeaweedFsFixture storage)
{
    private static readonly DateTimeOffset T = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private static ProviderClock.Sample At(double hostBeforeMs, double hostAfterMs, int providerSecond) =>
        new(T.AddMilliseconds(hostBeforeMs), T.AddMilliseconds(hostAfterMs), T.AddSeconds(providerSecond));

    [Fact]
    public void The_offset_is_bracketed_by_the_requests_around_the_providers_second_boundary()
    {
        Assert.Null(ProviderClock.Estimate(At(0, 2, 7), At(7, 9, 7)));

        // The provider passed second 8 after host 0.900 s and before host 0.910 s: host ≈ 0.905 s, so the provider
        // runs 7.095 s ahead, ± 5 ms.
        var estimate = ProviderClock.Estimate(At(900, 902, 7), At(907, 910, 8))!;

        Assert.Equal(TimeSpan.FromMilliseconds(7095), estimate.Offset);
        Assert.Equal(TimeSpan.FromMilliseconds(5), estimate.Uncertainty);
    }

    [Fact]
    public async Task A_provider_clock_beyond_the_tolerated_difference_fails_with_a_diagnostic_instead_of_waiting()
    {
        var calls = 0;
        Task<ProviderClock.Sample> Lagging(CancellationToken _)
        {
            // A provider clock far from the host's (a fixed date); its second ticks between the two samples.
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new ProviderClock.Sample(now, now, (calls++ == 0 ? T : T.AddSeconds(1))));
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProviderClock.WaitUntilPassedAsync(Lagging, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));

        Assert.Contains("provider clock differs", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_effective_expiry_is_what_the_presigned_url_encodes_when_that_is_later()
    {
        var url = new Uri("http://127.0.0.1:1/b/k?X-Amz-Date=20261202T120000Z&X-Amz-Expires=2&X-Amz-Signature=redacted");

        Assert.Equal(T.AddSeconds(2), ProviderClock.PresignedExpiry(url));
        Assert.Equal(T.AddSeconds(2), ProviderClock.EffectiveExpiry(T.AddSeconds(1.5), url));
        Assert.Equal(T.AddSeconds(2.5), ProviderClock.EffectiveExpiry(T.AddSeconds(2.5), url));
        Assert.Null(ProviderClock.PresignedExpiry(new Uri("http://127.0.0.1:1/b/k")));
    }

    [Fact]
    public async Task The_running_provider_clock_is_measurable_and_within_the_tolerated_difference()
    {
        using var http = new HttpClient();

        var clock = await ProviderClock.MeasureAsync(ProviderClock.HttpSampler(http, new Uri(storage.ServiceUrl)), TestContext.Current.CancellationToken);

        TestContext.Current.SendDiagnosticMessage($"provider clock: {clock}");
        Assert.True(clock.Offset.Duration() <= ProviderClock.MaxTolerated, clock.ToString());
        Assert.True(clock.Uncertainty < TimeSpan.FromMilliseconds(250), clock.ToString());
    }
}
