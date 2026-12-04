using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.UnitTests.Persistence;

/// <summary>
/// P1-D final concurrency review §4: a generation's command admission closes atomically with reading its in-flight count,
/// so a command is either admitted before the outcome is decided (and then seen in flight, which disqualifies the
/// transaction) or refused; and the deferred close of a busy connection runs exactly once, after the last command.
/// </summary>
public sealed class ScopeMarkerAdmissionTests
{
    [Fact]
    public void A_closed_or_ended_marker_admits_no_command()
    {
        var closed = new ScopeMarker();
        Assert.False(closed.CloseAdmission());
        Assert.False(closed.TryBeginCommand());

        var ended = new ScopeMarker();
        ended.End();
        Assert.False(ended.TryBeginCommand());
    }

    [Fact]
    public void Closing_with_a_command_in_flight_reports_it_and_the_drain_action_runs_once_after_the_last_command()
    {
        var marker = new ScopeMarker();
        Assert.True(marker.TryBeginCommand());
        Assert.True(marker.TryBeginCommand());
        Assert.True(marker.CloseAdmission());
        var drained = 0;
        marker.WhenDrained(() => drained++);

        marker.EndCommand();
        Assert.Equal(0, drained); // one command still in flight
        Assert.True(marker.Busy);
        marker.EndCommand();
        Assert.Equal(1, drained);
        marker.EndCommand(); // an extra end never runs it again or goes negative
        Assert.Equal(1, drained);
        Assert.False(marker.Busy);
    }

    /// <summary>A SaveChanges in progress (with no command in flight) is reported when the admission closes, without
    /// marking the provider busy; after the close no SaveChanges is admitted.</summary>
    [Fact]
    public void A_SaveChanges_in_progress_is_reported_at_closing_but_does_not_make_the_provider_busy()
    {
        var marker = new ScopeMarker();
        Assert.True(marker.TryBeginSave());
        Assert.True(marker.CloseAdmission());
        Assert.False(marker.Busy);
        Assert.False(marker.TryBeginSave());
        marker.EndSave();
        marker.EndSave(); // an extra end never goes negative
        Assert.False(new ScopeMarker().CloseAdmission());
    }

    [Fact]
    public void An_idle_marker_runs_the_drain_action_at_once()
    {
        var marker = new ScopeMarker();
        marker.CloseAdmission();
        var drained = 0;
        marker.WhenDrained(() => drained++);
        Assert.Equal(1, drained);
    }

    /// <summary>The race: a command is admitted while the outcome is being decided. Over many real two-thread races, an
    /// admitted command is always reported by <c>CloseAdmission</c>.</summary>
    [Fact]
    public void No_interleaving_admits_a_command_that_closing_did_not_see()
    {
        var violations = 0;
        for (var i = 0; i < 200_000; i++)
        {
            var marker = new ScopeMarker();
            using var start = new Barrier(2);
            var admitted = false;
            var child = new Thread(() =>
            {
                start.SignalAndWait(TestContext.Current.CancellationToken);
                admitted = marker.TryBeginCommand();
            });
            child.Start();
            start.SignalAndWait(TestContext.Current.CancellationToken);
            var reported = marker.CloseAdmission();
            child.Join();

            if (admitted && !reported)
            {
                violations++;
            }
        }

        Assert.Equal(0, violations);
    }
}
