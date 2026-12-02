using DotNet.Testcontainers.Containers;

namespace DocRelay.Tests.Shared;

/// <summary>
/// Narrowly scoped container-START retry for ONE specifically identified transient Docker failure (D01 test
/// infrastructure reliability, evidence: docs/evidence/D01-TEST-INFRASTRUCTURE-RELIABILITY.md):
/// <c>DockerApiException … failed programming external connectivity on endpoint … failed to listen on TCP socket:
/// address already in use</c>, raised while Docker publishes a RANDOM host port. It was observed twice in CI
/// (ClamAV fixture, PostgreSQL fixture), each time succeeding on a single rerun; its root cause is NOT established.
/// <list type="bullet">
/// <item>Only container start is retried, never a test or an assertion.</item>
/// <item>Only that exact error qualifies; every other error propagates unchanged on the first attempt.</item>
/// <item>At most <see cref="MaxAttempts"/> attempts in total; the last error propagates.</item>
/// <item>Each failed test container is disposed (only that container) before another is built; if that disposal
/// fails, both errors surface and nothing is retried. No host-wide Docker change, no prune.</item>
/// <item>Each retry writes one sanitized record (fixture name and attempt; no container id, port or message).</item>
/// </list>
/// </summary>
internal static class TransientPortPublicationRetry
{
    public const int MaxAttempts = 3;

    private static readonly List<string> RecordList = [];

    /// <summary>Sanitized retry records of this process (also written to standard error).</summary>
    public static IReadOnlyList<string> Records
    {
        get
        {
            lock (RecordList)
            {
                return RecordList.ToList();
            }
        }
    }

    public static bool IsPortPublicationConflict(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e.GetType().FullName == "Docker.DotNet.DockerApiException"
                && e.Message.Contains("programming external connectivity", StringComparison.Ordinal)
                && e.Message.Contains("failed to listen on TCP socket: address already in use", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Builds and starts a container, retrying ONLY the identified port-publication conflict.</summary>
    /// <param name="build">Builds a NEW container instance (a failed instance is never reused).</param>
    /// <param name="start">Starts it (normally <c>c.StartAsync(ct)</c>).</param>
    public static async Task<TContainer> StartAsync<TContainer>(string fixtureName, Func<TContainer> build, Func<TContainer, Task> start)
        where TContainer : IAsyncDisposable
    {
        for (var attempt = 1; ; attempt++)
        {
            var container = build();
            try
            {
                await start(container);
                return container;
            }
            catch (Exception error) when (attempt < MaxAttempts && IsPortPublicationConflict(error))
            {
                await DisposeFailedAsync(container, error);
                Record($"[fixture-retry] {fixtureName}: container start hit a transient Docker port-publication conflict (attempt {attempt} of {MaxAttempts}); the failed test container was disposed and a new one is started");
            }
            catch (Exception error)
            {
                await DisposeFailedAsync(container, error);
                throw;
            }
        }
    }

    /// <summary>Disposes only the failed test container. If that fails too, both errors surface (start error first)
    /// and no further attempt is made.</summary>
    private static async Task DisposeFailedAsync(IAsyncDisposable container, Exception startError)
    {
        try
        {
            await container.DisposeAsync();
        }
        catch (Exception disposeError)
        {
            throw new AggregateException("Container start failed, and disposing the failed test container failed too.", startError, disposeError);
        }
    }

    private static void Record(string line)
    {
        lock (RecordList)
        {
            RecordList.Add(line);
        }

        Console.Error.WriteLine(line);
    }
}
