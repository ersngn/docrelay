using System.Globalization;
using System.Web;

namespace DocRelay.Spikes.StorageScanner.Fixtures;

/// <summary>Provider clock minus test-host clock, with its measurement uncertainty (half-width).</summary>
public sealed record ProviderClockOffset(TimeSpan Offset, TimeSpan Uncertainty)
{
    public override string ToString() => string.Format(CultureInfo.InvariantCulture,
        "provider-minus-host {0:+0;-0;0} ms ± {1:0} ms", Offset.TotalMilliseconds, Uncertainty.TotalMilliseconds);
}

/// <summary>
/// Expiry tests against the running provider fixture (D01 test infrastructure reliability; evidence:
/// docs/evidence/D01-TEST-INFRASTRUCTURE-RELIABILITY.md). The provider decides expiry with ITS clock (the Docker VM's),
/// the grant is signed with the host's. Waiting on the host clock alone let a provider clock that lagged the host
/// accept an expired grant (observed once locally, 1.5–3 s after host-side expiry).
/// <list type="bullet">
/// <item>The provider clock is measured from its whole-second <c>Date</c> header: the instant it advances lies
/// between two host-timed requests, so request latency becomes the stated uncertainty.</item>
/// <item>The wait ends when the provider clock has certainly passed the grant's effective expiry plus the test's
/// margin (uncertainty included).</item>
/// <item>A difference beyond <see cref="MaxTolerated"/> fails with a diagnostic; it is never compensated.</item>
/// </list>
/// </summary>
public static class ProviderClock
{
    public static readonly TimeSpan MaxTolerated = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan MeasureFor = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(5);

    /// <summary>One request: host time before sending and after the response headers; the provider's Date header.</summary>
    public readonly record struct Sample(DateTimeOffset HostBefore, DateTimeOffset HostAfter, DateTimeOffset ProviderDate);

    /// <summary>
    /// From two consecutive samples: when the provider's Date advanced, the provider passed that whole second after
    /// stamping the first (so after its HostBefore) and before stamping the second (so before its HostAfter).
    /// </summary>
    public static ProviderClockOffset? Estimate(Sample previous, Sample next)
    {
        if (next.ProviderDate <= previous.ProviderDate)
        {
            return null;
        }

        var halfWidth = (next.HostAfter - previous.HostBefore) / 2;
        return new ProviderClockOffset(next.ProviderDate - (previous.HostBefore + halfWidth), halfWidth);
    }

    public static async Task<ProviderClockOffset> MeasureAsync(Func<CancellationToken, Task<Sample>> sample, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + MeasureFor;
        var previous = await sample(ct);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(PollEvery, ct);
            var next = await sample(ct);
            if (Estimate(previous, next) is { } estimate)
            {
                return estimate;
            }

            previous = next;
        }

        throw new InvalidOperationException($"The provider Date header did not advance within {MeasureFor.TotalSeconds:0} s; its clock cannot be measured.");
    }

    /// <summary>Samples the provider fixture's S3 endpoint (an anonymous GET; only the Date header is read).</summary>
    public static Func<CancellationToken, Task<Sample>> HttpSampler(HttpClient http, Uri serviceUrl) => async ct =>
    {
        var before = DateTimeOffset.UtcNow;
        using var response = await http.GetAsync(serviceUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        var after = DateTimeOffset.UtcNow;
        return new Sample(before, after, response.Headers.Date
            ?? throw new InvalidOperationException("The provider sent no Date header; its clock cannot be measured."));
    };

    /// <summary>Waits until the provider clock has certainly passed <paramref name="instant"/> + <paramref name="margin"/>.</summary>
    public static async Task<ProviderClockOffset> WaitUntilPassedAsync(Func<CancellationToken, Task<Sample>> sample, DateTimeOffset instant, TimeSpan margin, CancellationToken ct)
    {
        var clock = await MeasureAsync(sample, ct);
        if (clock.Offset.Duration() > MaxTolerated)
        {
            throw new InvalidOperationException(
                $"The provider clock differs from the test host clock beyond the {MaxTolerated.TotalSeconds:0} s these expiry tests tolerate ({clock}). Check the Docker VM clock; the difference is not compensated.");
        }

        // Provider now >= host now + offset - uncertainty.
        var wait = instant + margin - clock.Offset + clock.Uncertainty - DateTimeOffset.UtcNow;
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, ct);
        }

        return clock;
    }

    /// <summary>
    /// The instant a SigV4 presigned URL stops being valid, from what was actually signed: X-Amz-Date (whole seconds)
    /// plus X-Amz-Expires. Null when the URL carries neither.
    /// </summary>
    public static DateTimeOffset? PresignedExpiry(Uri url)
    {
        var query = HttpUtility.ParseQueryString(url.Query);
        return query["X-Amz-Date"] is { } date && query["X-Amz-Expires"] is { } seconds
            && DateTimeOffset.TryParseExact(date, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var signedAt)
            && int.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var lifetime)
            ? signedAt.AddSeconds(lifetime)
            : null;
    }

    /// <summary>The later of the host-side expiry the grant reports and what the presigned URL actually encodes.</summary>
    public static DateTimeOffset EffectiveExpiry(DateTimeOffset reportedExpiry, Uri url) =>
        PresignedExpiry(url) is { } signed && signed > reportedExpiry ? signed : reportedExpiry;
}
