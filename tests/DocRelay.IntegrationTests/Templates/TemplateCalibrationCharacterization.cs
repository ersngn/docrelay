using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocRelay.BuildingBlocks.Endpoints;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Verification;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.Templates.MemoryCharacterization;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T02-T01 calibration (design §10.7, §10.9, §21.5, §22.14; owner checkpoint), opt-in: skipped unless
/// <c>T02_CALIBRATION_PATH</c> is set. The published API runs in a throwaway <c>linux/arm64</c> container
/// (<c>mcr.microsoft.com/dotnet/aspnet:10.0.16-noble</c>, workstation GC, no GC settings, <c>--memory</c> equal to
/// <c>--memory-swap</c>, no CPU limit) against an isolated PostgreSQL 17.8 database; a test-only startup hook samples the
/// managed heap; cgroup memory is read from the container. Workloads are the T01-T03 generators. Every number this
/// produces is evidence for the owner's calibration gate, never an approved production value. Synthetic data only.
/// <para>Environment: <c>T02_CALIBRATION_PATH</c> (JSON-lines output), <c>T02_CALIBRATION_PUBLISH</c> (published API
/// directory), <c>T02_CALIBRATION_HOOK</c> (directory of the sampler hook), <c>T02_CALIBRATION_PROFILE</c> (k | baseline |
/// sustained | page), <c>T02_CALIBRATION_MEMORY</c> (for example 512m), <c>T02_CALIBRATION_SETTINGS</c> (<c>key=value;…</c>
/// configuration overrides), <c>T02_CALIBRATION_MINUTES</c> (sustained length).</para>
/// </summary>
public sealed class TemplateCalibrationCharacterization(PostgresFixture fixture)
{
    private const string Image = "mcr.microsoft.com/dotnet/aspnet:10.0.16-noble";
    private static readonly string? Output = Environment.GetEnvironmentVariable("T02_CALIBRATION_PATH");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Calibrate()
    {
        Assert.SkipUnless(Output is { Length: > 0 }, "opt-in calibration (set T02_CALIBRATION_PATH)");
        var profile = Environment.GetEnvironmentVariable("T02_CALIBRATION_PROFILE") ?? "k";
        var memory = Environment.GetEnvironmentVariable("T02_CALIBRATION_MEMORY") ?? "2g";
        var overrides = (Environment.GetEnvironmentVariable("T02_CALIBRATION_SETTINGS") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries).Select(static p => p.Split('=', 2)).ToDictionary(static p => p[0], static p => (string?)p[1]);
        await using var run = await Container.StartAsync(fixture, memory, overrides);
        var record = new Dictionary<string, object?>
        {
            ["profile"] = profile, ["memory"] = memory, ["settings"] = Redacted(overrides), ["image"] = Image, ["started"] = DateTimeOffset.UtcNow,
            ["container"] = run.Describe,
        };
        try
        {
            record["result"] = profile switch
            {
                "k" => await KAsync(run),
                "baseline" => await BaselineAsync(run),
                "sustained" => await SustainedAsync(run, int.Parse(Environment.GetEnvironmentVariable("T02_CALIBRATION_MINUTES") ?? "10", CultureInfo.InvariantCulture)),
                "page" => await PageAsync(run, int.Parse(Environment.GetEnvironmentVariable("T02_CALIBRATION_PAGE_ITEMS") ?? "10", CultureInfo.InvariantCulture)),
                _ => throw new InvalidOperationException(profile),
            };
        }
        catch (Exception e)
        {
            record["error"] = e.GetType().Name; // the type only: messages may carry Docker output (delta security review nit 1)
        }

        record["finished"] = DateTimeOffset.UtcNow;
        record["memorySummary"] = run.Summary();
        record["exit"] = await run.StateAsync();
        record["outOfMemoryInLogs"] = await run.LogsContainAsync("Out of memory");
        await File.AppendAllTextAsync(Output!, JsonSerializer.Serialize(record) + "\n", Ct);
    }

    // ---------- profiles ----------

    /// <summary>
    /// k: the per-request peak managed heap for each workload (c concurrent requests, each by its own principal in its own
    /// workspace, repeated), divided by the body bytes (writes) or by the size statement's S (reads).
    /// </summary>
    private static async Task<object> KAsync(Container run)
    {
        // Database writes are bounded on this machine (Docker Desktop's VM disk grows on the host): each client reuses one draft;
        // valid maximal workloads run one round, failing ones (nothing persisted) two.
        const int concurrency = 3;
        var clients = new List<(Client Client, Guid Workspace)>();
        var drafts = new List<(Guid Id, string Tag)>();
        for (var i = 0; i < concurrency; i++)
        {
            var c = await run.WorkspaceClientAsync();
            clients.Add(c);
            drafts.Add(await c.Client.TemplateAsync(c.Workspace));
        }

        var results = new List<object>();
        foreach (var (workload, rounds) in new[]
        {
            ("late-failure", 2), ("late-problems-100-fields", 2), ("malformed-late", 2), ("duplicate-members", 2),
            ("ascii-compact", 1), ("fourbyte-compact", 1), ("bmp-escaped", 1), ("edge-w", 1), ("near-budget-padded", 1),
        })
        {
            var body = Workloads.Build(workload);
            for (var round = 0; round < rounds; round++)
            {
                var baseLine = await run.QuietBaselineAsync();
                var mark = run.Mark();
                var statuses = await Task.WhenAll(clients.Select((c, i) => c.Client.SendAsync(HttpMethod.Put,
                    $"/api/v1/workspaces/{c.Workspace:D}/templates/{drafts[i].Id:D}/draft", Bytes(body), new() { ["If-Match"] = drafts[i].Tag })));
                var peak = run.PeakLiveSince(mark);
                for (var i = 0; i < concurrency; i++)
                {
                    if (statuses[i].Status == 200)
                    {
                        drafts[i] = (drafts[i].Id, statuses[i].ETag!);
                    }
                }

                results.Add(new
                {
                    workload, round, bytes = body.Length, concurrency, statuses = statuses.Select(static s => s.Status).ToArray(),
                    baseLine, peak, perRequest = (peak - baseLine) / concurrency, k = (double)(peak - baseLine) / concurrency / body.Length,
                    latencyMs = statuses.Max(static s => s.TotalMs),
                });

                if (statuses.All(static s => s.Status == 200) && workload is "ascii-compact" or "fourbyte-compact" or "bmp-escaped" or "edge-w")
                {
                    // Reads of the version just written (k relative to the size statement's S), twice.
                    var size = await run.SizeAsync(drafts[0].Id);
                    for (var read = 0; read < 2; read++)
                    {
                        var readBase = await run.QuietBaselineAsync();
                        var readMark = run.Mark();
                        var gets = await Task.WhenAll(clients.Select((c, i) => c.Client.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{c.Workspace:D}/templates/{drafts[i].Id:D}/draft", null)));
                        var readPeak = run.PeakLiveSince(readMark);
                        results.Add(new
                        {
                            workload = "read-" + workload, round = read, s = size, emitted = gets.Max(static g => g.Bytes), concurrency,
                            statuses = gets.Select(static g => g.Status).ToArray(), baseLine = readBase, peak = readPeak,
                            perRequest = (readPeak - readBase) / concurrency, k = (double)(readPeak - readBase) / concurrency / size,
                            latencyMs = gets.Max(static g => g.TotalMs),
                        });
                    }
                }
            }
        }

        return results;
    }

    /// <summary>B: the heap under the non-gated workloads (sign-in, Contacts, listTemplates, getTemplate, metadata updates).</summary>
    private static async Task<object> BaselineAsync(Container run)
    {
        var clients = new List<(Client Client, Guid Workspace)>();
        for (var i = 0; i < 8; i++)
        {
            clients.Add(await run.WorkspaceClientAsync());
        }

        // 100 templates with maximal names and descriptions per workspace for listTemplates pages of 100 items (MEM-3+).
        foreach (var (client, workspace) in clients.Take(2))
        {
            for (var i = 0; i < 100; i++)
            {
                var name = new string('N', 150) + i.ToString("D3", CultureInfo.InvariantCulture);
                await client.SendAsync(HttpMethod.Post, $"/api/v1/workspaces/{workspace:D}/templates",
                    Bytes(Encoding.UTF8.GetBytes(TemplateTestKit.CreateBody(name, new string('ş', 2000), TemplateTestKit.Field("a", 0)))), Key());
            }
        }

        var mark = run.Mark();
        var stats = new Stats();
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await Task.WhenAll(clients.Select((c, i) => Task.Run(async () =>
        {
            var n = 0;
            while (!stop.IsCancellationRequested)
            {
                var route = (n++ + i) % 5;
                var r = route switch
                {
                    0 => await c.Client.SendAsync(HttpMethod.Post, $"/api/v1/workspaces/{c.Workspace:D}/contacts",
                        TemplateKestrelKit.Json(new { type = "person", displayName = "Synthetic", email = $"c{Guid.NewGuid():N}@example.test", locale = "tr" }), Key()),
                    1 => await c.Client.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{c.Workspace:D}/contacts?limit=100", null),
                    2 => await c.Client.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{c.Workspace:D}/templates?limit=100", null),
                    3 => await c.Client.SendAsync(HttpMethod.Get, "/api/v1/auth/session", null),
                    _ => await c.Client.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{clients[0].Workspace:D}/templates?limit=100&search=NNN", null),
                };
                stats.Add("route-" + route, r);
            }
        })));
        return new { window = run.LiveDistributionSince(mark), stats = stats.Report() };
    }

    /// <summary>
    /// Sustained (≥ 10 minutes) admission-controlled mixed load, then a saturation phase (budget full) and a recovery check
    /// (design §10.7; MEM-4, FEAS-9, ADM-9, ADM-10). Writes are mostly late failures (full parse cost, nothing persisted) to
    /// keep the database small on this machine; successful maximal writes are bounded in number.
    /// </summary>
    private static async Task<object> SustainedAsync(Container run, int minutes)
    {
        var writers = new List<(Client Client, Guid Workspace)>();
        var w1 = await run.WorkspaceClientAsync();
        var w2 = await run.WorkspaceClientAsync();
        var w3 = await run.WorkspaceClientAsync();
        foreach (var (owner, ws) in new[] { w1, w2, w3 })
        {
            writers.Add((owner, ws));
            writers.Add((await run.MemberAsync(ws, "member"), ws));
        }

        var readers = new List<(Client Client, Guid Workspace, Guid Template)>();
        foreach (var (owner, ws) in new[] { w1, w2 })
        {
            var (id, tag) = await owner.TemplateAsync(ws);
            var put = await owner.SendAsync(HttpMethod.Put, $"/api/v1/workspaces/{ws:D}/templates/{id:D}/draft", Bytes(Workloads.Build("ascii-compact")), new() { ["If-Match"] = tag });
            Assert.Equal(200, put.Status);
            readers.Add((await run.MemberAsync(ws, "member"), ws, id));
            readers.Add((await run.MemberAsync(ws, "admin"), ws, id));
        }

        var contacts = new List<(Client Client, Guid Workspace)>();
        for (var i = 0; i < 4; i++)
        {
            contacts.Add(await run.WorkspaceClientAsync());
        }

        // Every template is created before the measured phases: under saturation a create is (correctly) refused 429/503.
        var writerTemplates = new List<(Guid Id, string Tag)>();
        foreach (var (client, ws) in writers)
        {
            writerTemplates.Add(await client.TemplateAsync(ws));
        }

        var extraTemplates = new List<(Guid Id, string Tag)>();
        for (var x = 0; x < 12; x++)
        {
            var extra = writers[x % writers.Count];
            extraTemplates.Add(await extra.Client.TemplateAsync(extra.Workspace));
        }

        var late = Workloads.Build("late-failure");
        var edge = Workloads.Build("edge-w");
        var four = Workloads.Build("fourbyte-compact");
        var stats = new Stats();
        var successfulWrites = 0;
        var mark = run.Mark();

        async Task Phase(TimeSpan length, int extraWriters, string label)
        {
            using var stop = new CancellationTokenSource(length);
            var tasks = new List<Task>();
            for (var w = 0; w < writers.Count; w++)
            {
                var (client, ws) = writers[w];
                var (id, tag) = writerTemplates[w];
                tasks.Add(Task.Run(async () =>
                {
                    var n = 0;
                    while (!stop.IsCancellationRequested)
                    {
                        // At most 6 successful maximal writes in a run (database size on this machine); otherwise late failures,
                        // which cost a full parse and persist nothing.
                        var body = n++ % 8 == 7 && Interlocked.Increment(ref successfulWrites) <= 6 ? (n % 16 == 0 ? edge : four) : late;
                        var r = await client.SendAsync(HttpMethod.Put, $"/api/v1/workspaces/{ws:D}/templates/{id:D}/draft", Bytes(body), new() { ["If-Match"] = tag });
                        stats.Add(label + ":write", r);
                        if (r.Status == 200)
                        {
                            tag = r.ETag ?? tag;
                        }
                    }

                    writerTemplates[writers.IndexOf((client, ws))] = (id, tag);
                }));
            }

            for (var x = 0; x < extraWriters; x++)
            {
                var extra = writers[x % writers.Count];
                var (id, tag) = extraTemplates[x];
                tasks.Add(Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        stats.Add(label + ":saturating-write", await extra.Client.SendAsync(HttpMethod.Put,
                            $"/api/v1/workspaces/{extra.Workspace:D}/templates/{id:D}/draft", Bytes(late), new() { ["If-Match"] = tag }));
                    }
                }));
            }

            foreach (var (client, ws, template) in readers)
            {
                tasks.Add(Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        stats.Add(label + ":read", await client.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{ws:D}/templates/{template:D}/draft", null));
                    }
                }));
            }

            foreach (var (client, ws) in contacts)
            {
                tasks.Add(Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        stats.Add(label + ":contacts-create", await client.SendAsync(HttpMethod.Post, $"/api/v1/workspaces/{ws:D}/contacts",
                            TemplateKestrelKit.Json(new { type = "person", displayName = "Synthetic", email = $"c{Guid.NewGuid():N}@example.test", locale = "tr" }), Key()));
                        stats.Add(label + ":contacts-list", await client.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{ws:D}/contacts?limit=50", null));
                    }
                }));
            }

            await Task.WhenAll(tasks);
        }

        await Phase(TimeSpan.FromMinutes(minutes), extraWriters: 0, "sustained");
        var sustained = run.LiveDistributionSince(mark);
        var saturationMark = run.Mark();
        await Phase(TimeSpan.FromMinutes(2), extraWriters: 12, "saturation");
        var saturation = run.LiveDistributionSince(saturationMark);

        // Recovery: after the load stops, a maximal write is admitted (every permit and reservation returned).
        // Recovery: once the load stops, a maximal (late-failure) write is admitted, i.e. answered 400 by validation, not 429/503.
        var (rid, rtag) = writerTemplates[4];
        var recovery = await w3.Client.SendAsync(HttpMethod.Put, $"/api/v1/workspaces/{w3.Workspace:D}/templates/{rid:D}/draft", Bytes(late), new() { ["If-Match"] = rtag });
        var after = run.Summary();
        return new { sustained, saturation, recoveryStatus = recovery.Status, afterLoad = after, stats = stats.Report() };
    }

    /// <summary>VP-1 (scaled on this machine): a page of <paramref name="items"/> published versions near S_max.</summary>
    private static async Task<object> PageAsync(Container run, int items)
    {
        var (owner, ws) = await run.WorkspaceClientAsync();
        var (id, tag) = await owner.TemplateAsync(ws);
        var body = Workloads.Build("ascii-compact");
        for (var i = 0; i < items; i++)
        {
            var put = await owner.SendAsync(HttpMethod.Put, $"/api/v1/workspaces/{ws:D}/templates/{id:D}/draft", Bytes(body), new() { ["If-Match"] = tag });
            Assert.Equal(200, put.Status);
            await run.PublishDraftAsync(id);
            if (i < items - 1)
            {
                var view = await owner.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{ws:D}/templates/{id:D}", null);
                var created = await owner.SendAsync(HttpMethod.Post, $"/api/v1/workspaces/{ws:D}/templates/{id:D}/draft", null,
                    new() { ["If-Match"] = view.ETag!, ["Idempotency-Key"] = $"t02-{Guid.NewGuid():N}" });
                Assert.Equal(201, created.Status);
                tag = created.ETag!;
            }
        }

        var size = await run.SizeAsync(id, published: true);
        var mark = run.Mark();
        var clock = Stopwatch.StartNew();
        var page = await owner.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{ws:D}/templates/{id:D}/versions?limit=100", null);
        var elapsed = clock.Elapsed;
        return new
        {
            items, s = size, status = page.Status, bytes = page.Bytes, firstByteMs = page.FirstByteMs, totalMs = elapsed.TotalMilliseconds,
            throughputBytesPerSecond = page.Bytes / Math.Max(0.001, (elapsed.TotalMilliseconds - page.FirstByteMs) / 1000),
            heap = run.LiveDistributionSince(mark),
        };
    }

    /// <summary>Numeric and duration settings are evidence; any other value is recorded as its key only.</summary>
    private static Dictionary<string, string?> Redacted(Dictionary<string, string?> overrides) =>
        overrides.ToDictionary(static kv => kv.Key, static kv =>
            kv.Value is { } v && (long.TryParse(v, CultureInfo.InvariantCulture, out _) || double.TryParse(v, CultureInfo.InvariantCulture, out _)
                || TimeSpan.TryParse(v, CultureInfo.InvariantCulture, out _)) ? v : (string?)"<redacted>");

    private static HttpContent Bytes(byte[] body) => TemplateKestrelKit.Bytes(body);

    private static Dictionary<string, string> Key() => new() { ["Idempotency-Key"] = $"t02-{Guid.NewGuid():N}" };

    // ---------- the container ----------

    private sealed class Container : IAsyncDisposable
    {
        private readonly ConcurrentQueue<(long Ms, long Live, long Committed, long Available)> _heap = new();
        private readonly ConcurrentQueue<(long Ms, long Current, long Peak, long Rss)> _cgroup = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly List<string> _directories = [];
        private Task? _sampler;
        private long _gcRead;

        private Container(IsolatedDatabase db, string name, Uri address, string outbound, string samples)
        {
            Db = db;
            Name = name;
            Address = address;
            Outbound = outbound;
            Samples = samples;
        }

        public IsolatedDatabase Db { get; }

        public string Name { get; }

        public Uri Address { get; private set; }

        public string Outbound { get; }

        public string Samples { get; }

        public Dictionary<string, object?> Describe { get; } = [];

        public static async Task<Container> StartAsync(PostgresFixture fixture, string memory, IDictionary<string, string?> overrides)
        {
            var publish = Environment.GetEnvironmentVariable("T02_CALIBRATION_PUBLISH") ?? throw new InvalidOperationException("T02_CALIBRATION_PUBLISH");
            var hook = Environment.GetEnvironmentVariable("T02_CALIBRATION_HOOK") ?? throw new InvalidOperationException("T02_CALIBRATION_HOOK");
            var db = await IsolatedDatabase.CreateAsync(fixture, "t02-calibration");
            var keys = Directory.CreateTempSubdirectory("t02cal-keys-").FullName;
            var outbound = Directory.CreateTempSubdirectory("t02cal-dp-").FullName;
            var samples = Directory.CreateTempSubdirectory("t02cal-samples-").FullName;
            var name = $"t02cal-{Guid.NewGuid():N}"[..20];
            string Host(string connection) => connection.Replace("Host=127.0.0.1", "Host=host.docker.internal", StringComparison.Ordinal)
                .Replace("Host=localhost", "Host=host.docker.internal", StringComparison.Ordinal);
            var settings = new Dictionary<string, string?>(TemplateTestKit.AdmissionSettings())
            {
                ["ASPNETCORE_URLS"] = "http://+:8080",
                ["ASPNETCORE_ENVIRONMENT"] = "Testing",
                ["DOTNET_STARTUP_HOOKS"] = "/hook/T02.GcSamplerHook.dll",
                ["T02_GC_SAMPLES"] = "/samples/gc.jsonl",
                [$"{CsrfOptions.SectionName}:AllowedOrigins:0"] = TestApiHost.PortalOrigin,
                [$"ConnectionStrings:{BuildingBlocks.Infrastructure.Persistence.PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}"] = Host(db.RuntimeConnectionString),
                [$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = Host(db.ControlConnectionString),
                [$"{ApiDataProtectionOptions.SectionName}:KeyDirectory"] = "/keys",
                [$"{ApiDataProtectionOptions.SectionName}:GenerateKeys"] = "true",
                [IdentityHarness.TermsVersionSetting] = IdentityHarness.TermsVersion,
                [IdentityHarness.MarketingVersionSetting] = IdentityHarness.MarketingVersion,
                [$"{VerificationTokenKeyOptions.SectionName}:ActiveKeyVersion"] = "1",
                [$"{VerificationTokenKeyOptions.SectionName}:Keys:1"] = IdentityHarness.NewKey(),
                [$"{OutboundProtectionOptions.SectionName}:KeyDirectory"] = "/outbound",
            };
            // Trusted proxy candidates for Docker Desktop's published-port path (the host as seen from the container).
            var proxies = new[] { "192.168.65.1", "192.168.65.254", "172.17.0.1", "0.250.250.254", "192.168.65.3" };
            for (var i = 0; i < proxies.Length; i++)
            {
                settings[$"{ApiPipeline.ForwardedHeadersSection}:KnownProxies:{i}"] = proxies[i];
            }

            foreach (var operation in new[] { "Register", "VerifyEmail", "ResendVerification", "SignIn", "GetBusinessCsrf" })
            {
                settings[$"Identity:RateLimits:{operation}:PermitLimit"] = "100000";
            }

            foreach (var operation in new[] { "ListTemplates", "CreateTemplate", "GetTemplate", "UpdateTemplateMetadata", "ListTemplateVersions", "GetTemplateVersion", "CreateTemplateDraft", "GetTemplateDraft", "ReplaceTemplateFields" })
            {
                settings[$"Templates:RateLimits:{operation}:PermitLimit"] = "1000000";
            }

            foreach (var (key, value) in overrides)
            {
                settings[key] = value;
            }

            // Secrets go through an env file in a 0700 temporary directory, never the docker command line (delta security review nit 1).
            var envDirectory = Directory.CreateTempSubdirectory("t02cal-env-").FullName;
            var envFile = Path.Combine(envDirectory, "api.env");
            await File.WriteAllLinesAsync(envFile, settings.Select(static kv => $"{kv.Key.Replace(":", "__", StringComparison.Ordinal)}={kv.Value}"), Ct);
            var args = new List<string>
            {
                "run", "-d", "--name", name, "--platform", "linux/arm64", "--memory", memory, "--memory-swap", memory,
                "--add-host", "host.docker.internal:host-gateway", "-p", "127.0.0.1::8080", "--env-file", envFile,
                "-v", $"{publish}:/app:ro", "-v", $"{hook}:/hook:ro", "-v", $"{keys}:/keys", "-v", $"{outbound}:/outbound", "-v", $"{samples}:/samples",
                Image, "dotnet", "/app/DocRelay.Api.dll",
            };

            // Cleanup is exception-safe from here on (delta security review Minor 1): a failure after docker run removes the
            // container, the database and every directory.
            var container = new Container(db, name, new Uri("http://127.0.0.1:1"), outbound, samples);
            container._directories.AddRange([keys, outbound, samples, envDirectory]);
            try
            {
                await Docker(args);
                File.Delete(envFile);
                var port = (await Docker(["port", name, "8080"])).Trim().Split('\n')[0].Split(':').Last();
                container.Address = new Uri($"http://127.0.0.1:{port}");
                container.Describe["memoryLimit"] = memory;
                container.Describe["imageId"] = (await Docker(["inspect", "-f", "{{.Image}}", name])).Trim();
                container.Describe["platform"] = "linux/arm64 (Docker Desktop VM, native Arm64)";
                await container.ReadyAsync();
            }
            catch
            {
                await container.DisposeAsync();
                throw;
            }

            container._sampler = Task.Run(container.SampleAsync);
            return container;
        }

        private async Task ReadyAsync()
        {
            using var http = new HttpClient { BaseAddress = Address, Timeout = TimeSpan.FromSeconds(5) };
            for (var i = 0; i < 120; i++)
            {
                try
                {
                    using var probe = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/csrf");
                    probe.Headers.Add("X-Forwarded-For", "10.0.0.1");
                    probe.Headers.Add("X-Forwarded-Proto", "https");
                    using var r = await http.SendAsync(probe, Ct);
                    if (r.StatusCode == HttpStatusCode.OK)
                    {
                        return;
                    }
                }
                catch (HttpRequestException)
                {
                }

                await Task.Delay(500, Ct);
            }

            throw new InvalidOperationException("the API container never became ready: " + await Docker(["logs", "--tail", "40", Name]));
        }

        private async Task SampleAsync()
        {
            var clock = Stopwatch.StartNew();
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var text = await Docker(["exec", Name, "sh", "-c",
                        "cat /sys/fs/cgroup/memory.current /sys/fs/cgroup/memory.peak; grep VmRSS /proc/1/status"]);
                    var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    var rss = long.Parse(lines[2].Split(':')[1].Trim().Split(' ')[0], CultureInfo.InvariantCulture) * 1024;
                    _cgroup.Enqueue((clock.ElapsedMilliseconds, long.Parse(lines[0], CultureInfo.InvariantCulture), long.Parse(lines[1], CultureInfo.InvariantCulture), rss));
                }
                catch (Exception) when (!_stop.IsCancellationRequested)
                {
                    // the container may be gone (out of memory): recorded by the final state
                }

                try
                {
                    ReadGc();
                }
                catch (Exception error) when (error is IOException or System.Text.Json.JsonException)
                {
                    // a partial line is read again on the next pass
                }

                await Task.Delay(1000);
            }
        }

        private void ReadGc()
        {
            var path = Path.Combine(Samples, "gc.jsonl");
            if (!File.Exists(path))
            {
                return;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.Seek(_gcRead, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (!line.EndsWith('}'))
                {
                    break;
                }

                _gcRead += Encoding.UTF8.GetByteCount(line) + 1;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                _heap.Enqueue((root.GetProperty("ms").GetInt64(), root.GetProperty("live").GetInt64(), root.GetProperty("committed").GetInt64(), root.GetProperty("available").GetInt64()));
            }
        }

        public long Mark()
        {
            ReadGc();
            return _heap.IsEmpty ? 0 : _heap.Last().Ms;
        }

        public long PeakLiveSince(long mark)
        {
            Thread.Sleep(300);
            ReadGc();
            return _heap.Where(h => h.Ms >= mark).Select(static h => h.Live).DefaultIfEmpty(0).Max();
        }

        /// <summary>The lowest live heap over a quiet 3-second window (garbage included: a conservative baseline).</summary>
        public async Task<long> QuietBaselineAsync()
        {
            await Task.Delay(3000, Ct);
            ReadGc();
            var last = _heap.IsEmpty ? 0 : _heap.Last().Ms;
            return _heap.Where(h => h.Ms >= last - 3000).Select(static h => h.Live).DefaultIfEmpty(0).Min();
        }

        public object LiveDistributionSince(long mark)
        {
            ReadGc();
            var live = _heap.Where(h => h.Ms >= mark).Select(static h => h.Live).Order().ToArray();
            long P(double q) => live.Length == 0 ? 0 : live[Math.Min(live.Length - 1, (int)(q * live.Length))];
            return new { samples = live.Length, p50 = P(0.5), p95 = P(0.95), p99 = P(0.99), max = live.LastOrDefault() };
        }

        public object Summary()
        {
            ReadGc();
            return new
            {
                heapMaxLive = _heap.Select(static h => h.Live).DefaultIfEmpty(0).Max(),
                heapMaxCommitted = _heap.Select(static h => h.Committed).DefaultIfEmpty(0).Max(),
                gcAvailable = _heap.Select(static h => h.Available).DefaultIfEmpty(0).Max(),
                cgroupMaxCurrent = _cgroup.Select(static c => c.Current).DefaultIfEmpty(0).Max(),
                cgroupPeak = _cgroup.Select(static c => c.Peak).DefaultIfEmpty(0).Max(),
                rssMax = _cgroup.Select(static c => c.Rss).DefaultIfEmpty(0).Max(),
                cgroupSamples = _cgroup.Count,
                heapSamples = _heap.Count,
            };
        }

        public async Task<object> StateAsync()
        {
            var state = (await Docker(["inspect", "-f", "{{.State.Status}} {{.State.ExitCode}} {{.State.OOMKilled}}", Name])).Trim();
            string events;
            try
            {
                events = (await Docker(["exec", Name, "cat", "/sys/fs/cgroup/memory.events"])).Replace('\n', ' ');
            }
            catch (InvalidOperationException)
            {
                events = "unavailable (container not running)";
            }

            return new { state, memoryEvents = events };
        }

        public async Task<bool> LogsContainAsync(string text) => (await Docker(["logs", Name], allowStderr: true)).Contains(text, StringComparison.Ordinal);

        public Task<long> SizeAsync(Guid templateId, bool published = false) => Admin.ScalarAsync<long>(Db, $"""
            SELECT coalesce(max(s), 0) FROM (SELECT (SELECT coalesce(sum(octet_length(f.config::text) + octet_length(f.field_key) + octet_length(f.label)
                + coalesce(octet_length(f.help_text), 0) + octet_length(f.type) + 64), 0) FROM templates.template_fields f WHERE f.template_version_id = v.id) AS s
            FROM templates.template_versions v WHERE v.template_id = $1 AND v.status = '{(published ? "published" : "draft")}') x
            """, templateId);

        public async Task PublishDraftAsync(Guid templateId)
        {
            var draft = await Admin.ScalarAsync<Guid>(Db, "SELECT id FROM templates.template_versions WHERE template_id = $1 AND status = 'draft'", templateId);
            await Admin.ExecAsync(Db, "UPDATE templates.template_versions SET status = 'published', published_at = clock_timestamp() WHERE id = $1", draft);
            await Admin.ExecAsync(Db, "UPDATE templates.templates SET status = 'published', current_published_version_id = $2 WHERE id = $1", templateId, draft);
        }

        /// <summary>A new signed-in owner and the workspace it creates.</summary>
        public async Task<(Client Client, Guid Workspace)> WorkspaceClientAsync()
        {
            var client = await SignedInAsync();
            var created = await client.SendAsync(HttpMethod.Post, "/api/v1/workspaces", TemplateKestrelKit.Json(Workspaces.WorkspaceTestKit.Body()),
                new() { ["Idempotency-Key"] = Workspaces.WorkspaceTestKit.NewKey() });
            Assert.Equal(201, created.Status);
            return (client, JsonDocument.Parse(created.Text!).RootElement.GetProperty("id").GetGuid());
        }

        public async Task<Client> MemberAsync(Guid workspace, string role)
        {
            var client = await SignedInAsync();
            await Workspaces.WorkspaceFixtures.AddMemberAsync(Db, workspace, client.UserId, role);
            return client;
        }

        private async Task<Client> SignedInAsync()
        {
            var client = new Client(Address);
            await client.RefreshCsrfAsync();
            var email = $"t02cal-{Guid.NewGuid():N}@example.test";
            Assert.Equal(200, (await client.SendAsync(HttpMethod.Post, "/api/v1/auth/register", TemplateKestrelKit.Json(new { email, locale = "en" }))).Status);
            string token;
            await using (var harness = IdentityHarness.Create(Db, keyDirectory: Outbound))
            {
                token = (await harness.QueuedTokensAsync(email)).Last();
            }

            Assert.Equal(204, (await client.SendAsync(HttpMethod.Post, "/api/v1/auth/email/verify", TemplateKestrelKit.Json(new Dictionary<string, object?>
            {
                ["token"] = token, ["displayName"] = "Synthetic Owner", ["password"] = SessionTestKit.Passphrase, ["acceptTerms"] = true,
                ["termsVersion"] = IdentityHarness.TermsVersion, ["locale"] = "en",
            }))).Status);
            Assert.Equal(200, (await client.SendAsync(HttpMethod.Post, "/api/v1/auth/session", TemplateKestrelKit.Json(SessionBrowser.Login(email, SessionTestKit.Passphrase)))).Status);
            await client.RefreshCsrfAsync();
            client.UserId = await Admin.ScalarAsync<Guid>(Db, "SELECT id FROM identity.users WHERE normalized_email = upper($1)", email);
            return client;
        }

        /// <summary>Each cleanup step runs even if an earlier one fails (delta security review Minor 1).</summary>
        public async ValueTask DisposeAsync()
        {
            try
            {
                await _stop.CancelAsync();
                if (_sampler is not null)
                {
                    await _sampler;
                }
            }
            catch (Exception)
            {
                // a faulted sampler must not keep the container, the database or the keys alive
            }
            finally
            {
                try
                {
                    await Docker(["rm", "-f", Name], allowStderr: true);
                }
                finally
                {
                    try
                    {
                        await TestCleanup.DisposeAllAsync(Db);
                    }
                    finally
                    {
                        foreach (var directory in _directories.Where(Directory.Exists))
                        {
                            Directory.Delete(directory, recursive: true);
                        }

                        _stop.Dispose();
                    }
                }
            }
        }

        private static async Task<string> Docker(IReadOnlyList<string> args, bool allowStderr = false)
        {
            var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args)
            {
                start.ArgumentList.Add(a);
            }

            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0 && !allowStderr)
            {
                throw new InvalidOperationException($"docker {args[0]} failed: {(await stderr).Trim()}");
            }

            return await stdout + (allowStderr ? await stderr : "");
        }
    }

    /// <summary>A browser-shaped client behind the (simulated) TLS-terminating proxy.</summary>
    private sealed class Client(Uri address)
    {
        private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);
        private readonly HttpClient _http = new(new SocketsHttpHandler { UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(30) })
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromMinutes(10),
        };

        private readonly string _peer = $"10.{Random.Shared.Next(0, 255)}.{Random.Shared.Next(0, 255)}.{Random.Shared.Next(1, 254)}";
        private string? _csrf;

        public Guid UserId { get; set; }

        public async Task RefreshCsrfAsync()
        {
            var r = await SendAsync(HttpMethod.Get, "/api/v1/auth/csrf", null, withCsrf: false);
            _csrf = JsonDocument.Parse(r.Text!).RootElement.GetProperty("token").GetString();
        }

        public async Task<(Guid Id, string Tag)> TemplateAsync(Guid workspace)
        {
            var created = await SendAsync(HttpMethod.Post, $"/api/v1/workspaces/{workspace:D}/templates",
                TemplateKestrelKit.Bytes(Encoding.UTF8.GetBytes(TemplateTestKit.CreateBody("T", null, TemplateTestKit.Field("a", 0)))), Key());
            Assert.Equal(201, created.Status);
            var id = JsonDocument.Parse(created.Text!).RootElement.GetProperty("id").GetGuid();
            var draft = await SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{workspace:D}/templates/{id:D}/draft", null);
            return (id, draft.ETag!);
        }

        public async Task<Result> SendAsync(HttpMethod method, string path, HttpContent? content, Dictionary<string, string>? headers = null, bool withCsrf = true)
        {
            using var request = new HttpRequestMessage(method, path) { Content = content };
            request.Headers.Add("X-Forwarded-For", _peer);
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("Origin", TestApiHost.PortalOrigin);
            if (_cookies.Count > 0)
            {
                request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(static c => $"{c.Key}={c.Value}")));
            }

            if (withCsrf && _csrf is not null)
            {
                request.Headers.Add(CsrfOptions.HeaderName, _csrf);
            }

            foreach (var (name, value) in headers ?? [])
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            var clock = Stopwatch.StartNew();
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
                var firstByte = clock.Elapsed.TotalMilliseconds;
                if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
                {
                    foreach (var header in setCookies)
                    {
                        var pair = header.Split(';')[0];
                        var name = pair[..pair.IndexOf('=', StringComparison.Ordinal)];
                        _cookies[name] = pair[(name.Length + 1)..];
                    }
                }

                var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
                var keep = bytes.Length <= 64 * 1024;
                return new Result((int)response.StatusCode, bytes.Length, keep ? Encoding.UTF8.GetString(bytes) : null, response.Headers.ETag?.ToString(),
                    firstByte, clock.Elapsed.TotalMilliseconds, null);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException)
            {
                return new Result(0, 0, null, null, 0, clock.Elapsed.TotalMilliseconds, e.GetType().Name);
            }
        }
    }

    private sealed record Result(int Status, long Bytes, string? Text, string? ETag, double FirstByteMs, double TotalMs, string? Error);

    /// <summary>Status counts and latency percentiles per label.</summary>
    private sealed class Stats
    {
        private readonly ConcurrentDictionary<string, ConcurrentQueue<Result>> _results = new();

        public void Add(string label, Result r) => _results.GetOrAdd(label, static _ => new()).Enqueue(r);

        public object Report() => _results.ToDictionary(static kv => kv.Key, static kv =>
        {
            var all = kv.Value.ToArray();
            var ms = all.Select(static r => r.TotalMs).Order().ToArray();
            double P(double q) => ms.Length == 0 ? 0 : ms[Math.Min(ms.Length - 1, (int)(q * ms.Length))];
            return (object)new
            {
                count = all.Length,
                statuses = all.GroupBy(static r => r.Status).ToDictionary(static g => g.Key.ToString(CultureInfo.InvariantCulture), static g => g.Count()),
                errors = all.Where(static r => r.Error is not null).GroupBy(static r => r.Error!).ToDictionary(static g => g.Key, static g => g.Count()),
                p50 = P(0.5), p95 = P(0.95), p99 = P(0.99), max = ms.LastOrDefault(),
            };
        });
    }
}
