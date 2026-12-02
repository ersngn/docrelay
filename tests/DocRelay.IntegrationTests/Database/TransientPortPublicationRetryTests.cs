using DocRelay.Tests.Shared;

namespace DocRelay.IntegrationTests.Database;

/// <summary>Offline tests of the bounded container-start retry (no Docker involved: synthetic containers).</summary>
public sealed class TransientPortPublicationRetryTests
{
    private const string Conflict =
        "Docker API responded with status code='InternalServerError', response='{\"message\":\"failed to set up container networking: driver failed programming external connectivity on endpoint x (0): failed to listen on TCP socket: address already in use\"}'";

    /// <summary>Same full type name as the Docker client's exception, so matching is by the real identity.</summary>
    private sealed class FakeContainer(Queue<Exception?> outcomes) : IAsyncDisposable
    {
        public int Disposed { get; private set; }

        public Task StartAsync() => outcomes.Dequeue() is { } error ? Task.FromException(error) : Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Disposed++;
            return ValueTask.CompletedTask;
        }
    }

    private static Exception DockerError(string message) => new Docker.DotNet.DockerApiException(System.Net.HttpStatusCode.InternalServerError, message);

    [Fact]
    public async Task Only_the_identified_conflict_is_retried_and_each_failed_container_is_disposed()
    {
        var outcomes = new Queue<Exception?>([DockerError(Conflict), DockerError(Conflict), null]);
        var built = new List<FakeContainer>();

        var started = await TransientPortPublicationRetry.StartAsync("synthetic", () => { var c = new FakeContainer(outcomes); built.Add(c); return c; }, c => c.StartAsync());

        Assert.Equal(3, built.Count);
        Assert.Equal([1, 1, 0], built.Select(c => c.Disposed));
        Assert.Same(built[2], started);
        Assert.Contains(TransientPortPublicationRetry.Records, r => r.StartsWith("[fixture-retry] synthetic:", StringComparison.Ordinal));
        Assert.DoesNotContain(TransientPortPublicationRetry.Records, r => r.Contains("0.0.0.0", StringComparison.Ordinal) || r.Contains("endpoint", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_retry_budget_is_bounded_and_the_last_error_propagates()
    {
        var outcomes = new Queue<Exception?>([DockerError(Conflict), DockerError(Conflict), DockerError(Conflict), null]);
        var built = 0;

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            TransientPortPublicationRetry.StartAsync("synthetic-exhausted", () => { built++; return new FakeContainer(outcomes); }, c => c.StartAsync()));

        Assert.Equal(TransientPortPublicationRetry.MaxAttempts, built);
        Assert.True(TransientPortPublicationRetry.IsPortPublicationConflict(error));
    }

    [Theory]
    [InlineData("Docker API responded with status code='InternalServerError', response='{\"message\":\"Bind for 0.0.0.0:5432 failed: port is already allocated\"}'")]
    [InlineData("Docker API responded with status code='NotFound', response='{\"message\":\"No such image: postgres:17.8-alpine\"}'")]
    [InlineData("failed programming external connectivity: something else")]
    public async Task Any_other_error_propagates_on_the_first_attempt(string message)
    {
        var outcomes = new Queue<Exception?>([DockerError(message), null]);
        var built = 0;

        await Assert.ThrowsAnyAsync<Exception>(() =>
            TransientPortPublicationRetry.StartAsync("synthetic-other", () => { built++; return new FakeContainer(outcomes); }, c => c.StartAsync()));

        Assert.Equal(1, built);
    }

    [Fact]
    public void A_non_docker_exception_with_the_same_text_is_not_treated_as_the_conflict() =>
        Assert.False(TransientPortPublicationRetry.IsPortPublicationConflict(new InvalidOperationException(Conflict)));
}
