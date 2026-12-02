using System.Globalization;
using Npgsql;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// The messaging test harness's application clock, aligned to the database server clock (D01 test infrastructure
/// reliability; evidence: docs/evidence/D01-TEST-INFRASTRUCTURE-RELIABILITY.md).
/// <para>Production writes a pointer's available_at from the application clock and decides eligibility with the
/// database's now() (unchanged here). In tests the database runs in a Docker VM whose clock can run behind the test
/// host; a just-queued pointer was then not yet claimable and helpers failed with "Sequence contains no matching
/// element". All historical failures were reproduced with the application clock 2 s ahead of the database.</para>
/// <para>The offset is measured once per harness with <c>clock_timestamp()</c> (best of three round trips). The clock
/// leans behind the database by half the round trip, so a value written "now" is never in the database's future.
/// A difference beyond <see cref="MaxTolerated"/> is not compensated: the harness fails with a diagnostic.</para>
/// </summary>
internal sealed class DatabaseAlignedClock : TimeProvider
{
    public static readonly TimeSpan MaxTolerated = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _host;

    private DatabaseAlignedClock(TimeProvider host, TimeSpan offset)
    {
        _host = host;
        Offset = offset;
    }

    /// <summary>Added to the host clock (database minus host, minus half the best round trip).</summary>
    public TimeSpan Offset { get; }

    public override DateTimeOffset GetUtcNow() => _host.GetUtcNow() + Offset;

    public static DatabaseAlignedClock Measure(string adminConnectionString, TimeProvider host)
    {
        using var connection = new NpgsqlConnection(adminConnectionString);
        connection.Open();
        using var command = new NpgsqlCommand("SELECT clock_timestamp()", connection);
        var best = (Offset: TimeSpan.Zero, RoundTrip: TimeSpan.MaxValue);
        for (var i = 0; i < 3; i++)
        {
            var before = host.GetUtcNow();
            var database = new DateTimeOffset((DateTime)command.ExecuteScalar()!, TimeSpan.Zero);
            var after = host.GetUtcNow();
            var roundTrip = after - before;
            if (roundTrip < best.RoundTrip)
            {
                best = (database - (before + (roundTrip / 2)), roundTrip);
            }
        }

        if (best.Offset.Duration() > MaxTolerated)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                "The database clock differs from the test host clock by {0:F0} ms (round trip {1:F0} ms), beyond the {2:F0} s these tests tolerate. Check the Docker VM clock; the difference is not compensated.",
                best.Offset.TotalMilliseconds, best.RoundTrip.TotalMilliseconds, MaxTolerated.TotalSeconds));
        }

        return new DatabaseAlignedClock(host, best.Offset - (best.RoundTrip / 2));
    }
}
