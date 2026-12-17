using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using DocRelay.BuildingBlocks.Infrastructure.Admission;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using static DocRelay.IntegrationTests.Templates.TemplateKestrelKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// CO-4b (design §22.5, §22.13; owner closeout): the lookup permit is held until the provider actually completes. A test-only
/// TCP proxy between the API and the control-plane database forwards everything except PostgreSQL's out-of-band cancel
/// request (a new connection whose first message, after the SSLRequest the proxy declines itself, is CancelRequest, code
/// 80877102), which it drops. The lookup's query
/// blocks behind a lock held by an administrator transaction; the caller falls back at 250 ms; at T_lkp (2 s) Npgsql sends
/// the cancel, which never arrives, waits its cancellation timeout (2 s, pinned) and breaks the connection; only then does
/// the provider complete and the permit return, exactly once. Application shutdown cancels a running lookup immediately.
/// Deterministic: every wait is an observed state (lock waits in <c>pg_stat_activity</c>, the coalescer snapshot, the
/// proxy's counters), bounded; no sleep orders events.
/// </summary>
public sealed class TemplateLookupProviderTests(PostgresFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CO_4b_the_permit_is_held_until_the_provider_completes_after_a_dropped_cancel_and_released_once()
    {
        await using var proxy = CancelDroppingProxy.Start(fixture.AdminConnectionString);
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(CO_4b_the_permit_is_held_until_the_provider_completes_after_a_dropped_cancel_and_released_once),
            databaseSettings: db => new Dictionary<string, string?>
            {
                [$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = proxy.Rewrite(db.ControlConnectionString),
            });
        var coalescer = kit.Host.Services.GetRequiredService<MembershipLookupCoalescer>();
        var (id, _, _) = await TemplateAsync(kit);
        Assert.Equal(0, coalescer.Snapshot().Running);

        await using var admin = new NpgsqlConnection(kit.Host.Db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        var tx = await admin.BeginTransactionAsync(Ct);
        await using (var lockTable = new NpgsqlCommand("LOCK TABLE workspace.memberships IN ACCESS EXCLUSIVE MODE", admin, tx))
        {
            await lockTable.ExecuteNonQueryAsync(Ct);
        }

        var completionsBefore = kit.Probe.LookupCompletions.Count;
        var cancelsBefore = proxy.CancelRequestsDropped;
        var start = Stopwatch.GetTimestamp();
        var read = kit.Owner.SendAsync(HttpMethod.Get, $"{kit.Path}/{id:D}/draft", null);
        Assert.True(await Until(() => LockWaiters(kit) >= 1, TimeSpan.FromSeconds(10)), "the lookup never waited on the lock");
        Assert.True(await Until(() => coalescer.Snapshot().Running == 1, TimeSpan.FromSeconds(10)), "the lookup never ran");

        // The permit stays held while the provider has not completed: through T_lkp and the dropped cancel.
        Assert.True(await Until(() => coalescer.Snapshot().Running == 0, TimeSpan.FromSeconds(30)), "the permit was never released");
        var released = Stopwatch.GetTimestamp();
        Assert.True(proxy.CancelRequestsDropped > cancelsBefore,
            $"Npgsql never sent a cancel request (the proxy dropped none; connections forwarded {proxy.ConnectionsForwarded}; held {Stopwatch.GetElapsedTime(start, released)}; lookup errors {string.Join(", ", kit.Probe.LookupErrors)})");
        Assert.True(kit.Probe.LookupCompletions.Count > completionsBefore, "the provider never completed");
        var providerDone = kit.Probe.LookupCompletions.Last();
        Assert.True(providerDone <= released, "the permit was released before the provider completed");
        var held = Stopwatch.GetElapsedTime(start, released);
        Assert.True(held >= TimeSpan.FromSeconds(3), $"held only {held}: released at T_lkp, before Npgsql's cancellation timeout");
        TestContext.Current.SendDiagnosticMessage($"CO-4b: permit held {held.TotalMilliseconds:F0} ms (T_lkp 2 s + cancellation timeout 2 s + break)");
        if (Environment.GetEnvironmentVariable("T02_CALIBRATION_PATH") is { Length: > 0 } evidence)
        {
            await File.AppendAllTextAsync(evidence, System.Text.Json.JsonSerializer.Serialize(new
            {
                row = "CO-4b", heldMs = held.TotalMilliseconds, cancelsDropped = proxy.CancelRequestsDropped - cancelsBefore,
                providerDoneToReleaseMs = Stopwatch.GetElapsedTime(providerDone, released).TotalMilliseconds,
            }) + "\n", Ct);
        }

        await tx.RollbackAsync(Ct);
        using (var response = await read)
        {
            Assert.Equal(HttpStatusCode.OK, response.Response!.StatusCode); // fell back to U at 250 ms; answered once the lock went
        }

        var s = coalescer.Snapshot();
        Assert.Equal((0, 0, 0, 0), (s.Entries, s.Running, s.Queued, s.Joiners)); // released exactly once: no negative or stale count
        await kit.QuiescentAsync();
    }

    [Fact]
    public async Task CO_4b_application_shutdown_cancels_a_running_lookup_at_once()
    {
        await using var proxy = CancelDroppingProxy.Start(fixture.AdminConnectionString);
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(CO_4b_application_shutdown_cancels_a_running_lookup_at_once),
            databaseSettings: db => new Dictionary<string, string?>
            {
                [$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = proxy.Rewrite(db.ControlConnectionString),
            });
        var coalescer = kit.Host.Services.GetRequiredService<MembershipLookupCoalescer>();
        var (id, _, _) = await TemplateAsync(kit);
        await using var admin = new NpgsqlConnection(kit.Host.Db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        var tx = await admin.BeginTransactionAsync(Ct);
        await using (var lockTable = new NpgsqlCommand("LOCK TABLE workspace.memberships IN ACCESS EXCLUSIVE MODE", admin, tx))
        {
            await lockTable.ExecuteNonQueryAsync(Ct);
        }

        var cancelsBefore = proxy.CancelRequestsDropped;
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var read = kit.Owner.SendAsync(HttpMethod.Get, $"{kit.Path}/{id:D}/draft", null, abort: abort.Token);
        Assert.True(await Until(() => coalescer.Snapshot().Running == 1, TimeSpan.FromSeconds(10)), "the lookup never ran");
        Assert.True(await Until(() => LockWaiters(kit) >= 1, TimeSpan.FromSeconds(10)), "the lookup never waited on the lock");
        var stopping = Stopwatch.GetTimestamp();
        kit.Host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        Assert.True(await Until(() => proxy.CancelRequestsDropped > cancelsBefore, TimeSpan.FromSeconds(10)), "shutdown never cancelled the lookup");
        var toCancel = Stopwatch.GetElapsedTime(stopping);
        Assert.True(toCancel < TimeSpan.FromSeconds(1.5), $"the cancel followed shutdown only after {toCancel} (T_lkp would be 2 s)");
        await abort.CancelAsync();
        (await read).Dispose();
        await tx.RollbackAsync(Ct);
    }

    /// <summary>Backends of this database waiting on a lock (the control-plane role's lookup and authorizer queries).</summary>
    private static int LockWaiters(TemplateKestrelKit kit) => (int)Identity.Admin.ScalarAsync<long>(kit.Host.Db,
        "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").GetAwaiter().GetResult();

    private static async Task<bool> Until(Func<bool> condition, TimeSpan bound)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > bound)
            {
                return false;
            }

            await Task.Delay(10, Ct); // observed state, bounded (the coalescer has no completion signal for tests)
        }

        return true;
    }

    private static async Task<(Guid Id, string TemplateTag, string DraftTag)> TemplateAsync(TemplateKestrelKit kit)
    {
        using var created = await kit.Owner.SendAsync(HttpMethod.Post, kit.Path,
            Bytes(System.Text.Encoding.UTF8.GetBytes(TemplateTestKit.CreateBody("T", null, TemplateTestKit.Field("a", 0)))),
            new Dictionary<string, string> { ["Idempotency-Key"] = TemplateTestKit.NewKey() });
        Assert.Equal(HttpStatusCode.Created, created.Response!.StatusCode);
        var id = (await TemplateTestKit.JsonAsync(created.Response)).GetProperty("id").GetGuid();
        using var draft = await kit.Owner.SendAsync(HttpMethod.Get, $"{kit.Path}/{id:D}/draft", null);
        return (id, created.Response.Headers.ETag!.ToString(), draft.Response!.Headers.ETag!.ToString());
    }

    /// <summary>A loopback TCP proxy to PostgreSQL that drops CancelRequest connections (test-only; synthetic database).</summary>
    private sealed class CancelDroppingProxy : IAsyncDisposable
    {
        private const int CancelRequestCode = 80877102;
        private const int SslRequestCode = 80877103;
        private readonly TcpListener _listener;
        private readonly string _upstreamHost;
        private readonly int _upstreamPort;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _tasks = [];
        private int _cancels;
        private int _forwarded;

        private CancelDroppingProxy(string upstreamHost, int upstreamPort)
        {
            _upstreamHost = upstreamHost;
            _upstreamPort = upstreamPort;
            _listener = new TcpListener(IPAddress.Loopback, 0);
        }

        public int CancelRequestsDropped => Volatile.Read(ref _cancels);

        public int ConnectionsForwarded => Volatile.Read(ref _forwarded);

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public static CancelDroppingProxy Start(string anyFixtureConnectionString)
        {
            var upstream = new NpgsqlConnectionStringBuilder(anyFixtureConnectionString);
            var proxy = new CancelDroppingProxy(upstream.Host!, upstream.Port);
            proxy._listener.Start();
            proxy._tasks.Add(Task.Run(proxy.AcceptAsync));
            return proxy;
        }

        public string Rewrite(string connectionString) =>
            new NpgsqlConnectionStringBuilder(connectionString) { Host = "127.0.0.1", Port = Port }.ConnectionString;

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                lock (_tasks)
                {
                    _tasks.Add(Task.Run(() => HandleAsync(client)));
                }
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                var downstream = client.GetStream();
                var header = new byte[8];
                try
                {
                    await downstream.ReadExactlyAsync(header, _stop.Token);
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or EndOfStreamException)
                {
                    return;
                }

                // Npgsql opens every connection, the cancel connection included, with an SSLRequest; the test database has no
                // TLS, so the proxy answers 'N' itself and inspects the next message (the startup or the CancelRequest).
                if (BinaryPrimitives.ReadInt32BigEndian(header) == 8 && BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4)) == SslRequestCode)
                {
                    try
                    {
                        await downstream.WriteAsync("N"u8.ToArray(), _stop.Token);
                        await downstream.ReadExactlyAsync(header, _stop.Token);
                    }
                    catch (Exception e) when (e is IOException or OperationCanceledException or EndOfStreamException)
                    {
                        return;
                    }
                }

                // The request code identifies a CancelRequest; its length depends on the key size (protocol 3.2 allows longer keys).
                if (BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4)) == CancelRequestCode)
                {
                    Interlocked.Increment(ref _cancels);
                    return; // dropped: the server never sees it
                }

                Interlocked.Increment(ref _forwarded);
                using var server = new TcpClient();
                await server.ConnectAsync(_upstreamHost, _upstreamPort, _stop.Token);
                var upstream = server.GetStream();
                await upstream.WriteAsync(header, _stop.Token);
                using var pair = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                var a = downstream.CopyToAsync(upstream, pair.Token);
                var b = upstream.CopyToAsync(downstream, pair.Token);
                try
                {
                    await Task.WhenAny(a, b);
                }
                finally
                {
                    await pair.CancelAsync(); // either side closed: close both (the break Npgsql performs reaches the server)
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            Task[] tasks;
            lock (_tasks)
            {
                tasks = [.. _tasks];
            }

            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception)
            {
                // closing sockets surface as faults here; the proxy is gone either way
            }

            _stop.Dispose();
        }
    }
}
