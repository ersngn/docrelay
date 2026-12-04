using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.UnitTests.Persistence;

/// <summary>
/// P1-D final concurrency review §2: the child lease of a joined operation and its completion are one atomic state, so a
/// nested operation is either admitted before the parent finished (and then reported by <c>Finish</c>, which disqualifies
/// the transaction) or refused. No interleaving admits a late child that <c>Finish</c> did not see.
/// </summary>
public sealed class JoinedOperationLeaseTests
{
    private static JoinedOperation Operation() => new(null!);

    [Fact]
    public void A_free_operation_lends_its_child_lease_once_and_takes_it_back()
    {
        var operation = Operation();

        Assert.True(operation.TryEnterChild());
        Assert.False(operation.TryEnterChild()); // one child at a time
        operation.ExitChild();
        Assert.True(operation.TryEnterChild());
    }

    [Fact]
    public void A_finished_operation_lends_no_child_lease()
    {
        var operation = Operation();

        Assert.False(operation.Finish()); // no child was running
        Assert.False(operation.TryEnterChild());
    }

    [Fact]
    public void Finishing_with_a_running_child_reports_it_and_the_lease_stays_closed_after_the_child_exits()
    {
        var operation = Operation();
        Assert.True(operation.TryEnterChild());

        Assert.True(operation.Finish()); // reported: the transaction is disqualified
        operation.ExitChild();
        Assert.False(operation.TryEnterChild());
    }

    /// <summary>
    /// The race of the review: a child checks "not finished", the parent finishes (seeing no child) and releases its own
    /// lease, then the child acquires. The invariant "a child admitted ⇒ Finish reported a running child" must hold for
    /// every interleaving; it is checked over many real two-thread races.
    /// </summary>
    [Fact]
    public void No_interleaving_admits_a_child_that_Finish_did_not_report()
    {
        var violations = 0;
        for (var i = 0; i < 200_000; i++)
        {
            var operation = Operation();
            using var start = new Barrier(2);
            var admitted = false;
            var reported = false;
            var child = new Thread(() =>
            {
                start.SignalAndWait(TestContext.Current.CancellationToken);
                admitted = operation.TryEnterChild();
            });
            child.Start();
            start.SignalAndWait(TestContext.Current.CancellationToken);
            reported = operation.Finish();
            child.Join();

            if (admitted && !reported)
            {
                violations++;
            }
        }

        Assert.Equal(0, violations);
    }
}
