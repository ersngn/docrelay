using Npgsql;

namespace DocRelay.IntegrationTests.Database;

/// <summary>Cleanup and partial-initialization behavior of the isolation helpers (D01 test infrastructure reliability).</summary>
public sealed class TestCleanupTests(PostgresFixture fixture)
{
    private sealed class Probe(Exception? failure = null) : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return failure is null ? ValueTask.CompletedTask : ValueTask.FromException(failure);
        }
    }

    [Fact]
    public async Task Every_created_item_is_disposed_even_when_an_earlier_disposal_fails()
    {
        var harnessFailure = new InvalidOperationException("synthetic harness disposal failure");
        var harness = new Probe(harnessFailure);
        var database = new Probe();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await TestCleanup.DisposeAllAsync(harness, null, database));

        Assert.Same(harnessFailure, error);
        Assert.True(database.Disposed);
    }

    [Fact]
    public async Task Items_never_created_are_skipped_and_several_failures_are_all_reported()
    {
        var first = new InvalidOperationException("first");
        var second = new InvalidOperationException("second");

        await TestCleanup.DisposeAllAsync(null, null);
        var error = await Assert.ThrowsAsync<AggregateException>(async () => await TestCleanup.DisposeAllAsync(new Probe(first), new Probe(second)));

        Assert.Equal([first, second], error.InnerExceptions);
    }

    [Fact]
    public async Task A_database_whose_setup_fails_after_creation_is_dropped_and_the_setup_error_surfaces()
    {
        string? name = null;
        var setupFailure = new InvalidOperationException("synthetic setup failure");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            IsolatedDatabase.CreateAsync(fixture, "isoSetupFails", afterCreate: created =>
            {
                name = created.Name;
                throw setupFailure;
            }));

        Assert.Same(setupFailure, error);
        Assert.NotNull(name);
        await using var server = new NpgsqlConnection(fixture.AdminConnectionString);
        await server.OpenAsync(TestContext.Current.CancellationToken);
        await using var exists = new NpgsqlCommand("SELECT count(*) FROM pg_catalog.pg_database WHERE datname = $1", server);
        exists.Parameters.Add(new NpgsqlParameter { Value = name });
        Assert.Equal(0L, (long)(await exists.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
    }
}
