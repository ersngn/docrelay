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
                "saturation" => await SaturationAsync(run),
                "page2" => await MaximalPageAsync(run),
                _ => throw new InvalidOperationException(profile),
            };
        }
        catch (Exception e)
        {
            record["error"] = e.GetType().Name; // the type only: messages may carry Docker output (delta security review nit 1)
            if (e is CalibrationStopException stop)
            {
                record["stoppedBecause"] = stop.Reason; // a fixed text of this class, never external output
            }
        }

        record["finished"] = DateTimeOffset.UtcNow;
        record["memorySummary"] = run.Summary();
        record["exit"] = await run.StateAsync();
        record["outOfMemoryInLogs"] = await run.LogsContainAsync("Out of memory");
        record["raw"] = await run.SaveRawAsync(profile);
        await File.AppendAllTextAsync(Output!, JsonSerializer.Serialize(record) + "\n", Ct);
    }

    // ---------- final calibration closeout (owner directive of 2026-12-15) ----------

    /// <summary>
    /// The host disk guard: Docker Desktop's VM disk grows on the host as the database writes, so every data-writing loop
    /// stops (and records why) before the host falls below 1.5 GiB free.
    /// </summary>
    private static void Guard()
    {
        if (new DriveInfo("/").AvailableFreeSpace < (3L << 29))
        {
            throw new CalibrationStopException("host free disk below 1.5 GiB");
        }
    }

    private sealed class CalibrationStopException(string reason) : Exception(reason)
    {
        public string Reason { get; } = reason;
    }

    /// <summary>A client read rate that the workload may change while a response streams (bytes per second; ∞ = unthrottled).</summary>
    private sealed class Rate(double bytesPerSecond)
    {
        private double _value = bytesPerSecond;

        public double Value
        {
            get => Volatile.Read(ref _value);
            set => Volatile.Write(ref _value, value);
        }

        public static Rate Unlimited => new(double.PositiveInfinity);
    }

    private static string Draft(Guid workspace, Guid template) => $"/api/v1/workspaces/{workspace:D}/templates/{template:D}/draft";

    /// <summary>
    /// Shared-budget saturation with real 503s (§3, Decision §4.1). Every request comes from an eligible principal with one request
    /// in flight (no own-cap involvement: not the per-principal metadata waiter, not P_u, not W). M is filled by eleven reads of
    /// maximal drafts (R = 4 S + 1 MiB ≈ 42 MiB each; twelve principals in three workspaces, four each, within W) whose clients
    /// read at 72 KiB/s (above the 64 KiB/s guarantee: legitimate slow clients). Docker Desktop's port proxy buffers about 9 MB
    /// of each response, so the server holds a reservation only while the last part drains (about 20 s); every saturated-phase
    /// probe therefore starts within that window: single probes (bounded wait → 503), a small gated read that fits the remainder
    /// (200), the ungated routes and Contacts, a maximal write, waiters cancelled by their clients, and staggered waves beyond the
    /// admission queue (Q_adm = 32; immediate 503s beside timed-out ones). Then the release and the recovery. The hook's gate
    /// series records bytes and waiters; memory comes from the managed heap and the container's cgroup.
    /// </summary>
    private static async Task<object> SaturationAsync(Container run)
    {
        var body = TemplateSizeDerivationTests.MaximalBody();
        async Task<List<(Client Client, Guid Workspace, Guid Template)>> Workspace(int principals)
        {
            var (owner, ws) = await run.WorkspaceClientAsync();
            var (template, _) = await owner.MaximalDraftAsync(ws, body);
            var list = new List<(Client, Guid, Guid)> { (owner, ws, template) };
            for (var i = 1; i < principals; i++)
            {
                list.Add((await run.MemberAsync(ws, "member"), ws, template));
            }

            return list;
        }

        // Holders per workspace: 4 at read k 4 (12 × 42 MiB requested, 11 fit M); 3 at read k 5 (9 × 52 MiB fit M, and
        // W_cap = 192 MiB admits 3 per workspace, so every holder is limited by M, not by its workspace).
        var perWorkspace = int.Parse(Environment.GetEnvironmentVariable("T02_SAT_HOLDERS_PER_WS") ?? "4", CultureInfo.InvariantCulture);
        var holders = new List<(Client Client, Guid Workspace, Guid Template)>();
        for (var w = 0; w < 3; w++)
        {
            holders.AddRange(await Workspace(perWorkspace));
        }

        var probes = new List<List<(Client Client, Guid Workspace, Guid Template)>>();
        for (var w = 0; w < 4; w++)
        {
            probes.Add(await Workspace(9));
        }

        var p1 = probes[0];
        var p2 = probes[1];
        var (small, _) = await p1[8].Client.TemplateAsync(p1[8].Workspace);
        var (writeTemplate, writeTag) = await p2[8].Client.TemplateAsync(p2[8].Workspace);
        var contacts = await run.WorkspaceClientAsync();
        var rows = new ConcurrentQueue<object>();
        var clock = Stopwatch.StartNew();
        async Task<StreamResult> Row(string phase, Task<StreamResult> request)
        {
            var started = clock.Elapsed.TotalMilliseconds;
            var r = await request;
            rows.Enqueue(new { phase, startedMs = started, r.Status, r.Code, r.RetryAfter, r.FirstByteMs, r.TotalMs, r.Bytes, r.ContentLength, r.Complete, r.Error });
            return r;
        }

        // A: before saturation a maximal read is admitted (full client speed), once per holder workspace.
        var markA = run.Mark();
        foreach (var w in new[] { 0, perWorkspace, 2 * perWorkspace })
        {
            await Row("A-before", holders[w].Client.StreamAsync(HttpMethod.Get, Draft(holders[w].Workspace, holders[w].Template), Rate.Unlimited));
        }

        // B: twelve holders, one request each.
        var holdRate = new Rate(72 * 1024);
        var markB = run.Mark();
        clock.Restart();
        var holds = holders.Select(h => Row("B0-holder", h.Client.StreamAsync(HttpMethod.Get, Draft(h.Workspace, h.Template), holdRate))).ToList();
        await Task.Delay(1000, Ct);
        var markSaturated = run.Mark();
        var phase = new List<Task>();

        // B1: single probes (one request each by five fresh principals).
        phase.AddRange(p1.Take(5).Select(p => (Task)Row("B1-probe", p.Client.StreamAsync(HttpMethod.Get, Draft(p.Workspace, p.Template), Rate.Unlimited))));

        // B2: a small gated read fits the remainder of M.
        phase.Add(Row("B2-small-gated-read", p1[5].Client.StreamAsync(HttpMethod.Get, Draft(p1[5].Workspace, small), Rate.Unlimited)));

        // B3: ungated routes and other modules, and a maximal write (R ≈ 78 MiB), while M is full.
        var mixed = new Stats();
        phase.Add(Task.Run(async () =>
        {
            mixed.Add("contacts-create", await contacts.Client.SendAsync(HttpMethod.Post, $"/api/v1/workspaces/{contacts.Workspace:D}/contacts",
                TemplateKestrelKit.Json(new { type = "person", displayName = "Synthetic", email = $"c{Guid.NewGuid():N}@example.test", locale = "tr" }), Key()));
            mixed.Add("contacts-list", await contacts.Client.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{contacts.Workspace:D}/contacts?limit=50", null));
            mixed.Add("session", await p1[6].Client.SendAsync(HttpMethod.Get, "/api/v1/auth/session", null));
            mixed.Add("list-templates", await p1[6].Client.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{p1[6].Workspace:D}/templates?limit=100", null));
            mixed.Add("get-template", await p1[6].Client.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{p1[6].Workspace:D}/templates/{p1[6].Template:D}", null));
        }));
        phase.Add(Row("B3-maximal-write", p2[8].Client.StreamAsync(HttpMethod.Put, Draft(p2[8].Workspace, writeTemplate), Rate.Unlimited,
            TemplateKestrelKit.Bytes(body), new() { ["If-Match"] = writeTag })));

        // B4: eight waiters (eight principals of one workspace) cancelled by their clients after 800 ms.
        phase.AddRange(p2.Take(8).Select(p => (Task)Task.Run(async () =>
        {
            using var cancel = new CancellationTokenSource(800);
            await Row("B4-cancelled-waiter", p.Client.StreamAsync(HttpMethod.Get, Draft(p.Workspace, p.Template), Rate.Unlimited, cancel: cancel.Token));
        })));
        await Task.WhenAll(phase);

        // B5: 36 waiters (one each, nine principals in each of four workspaces) in three waves 150 ms apart (within the metadata
        // stage's bounds), against Q_adm = 32.
        var waves = new List<Task>();
        for (var wave = 0; wave < 3; wave++)
        {
            waves.AddRange(probes.SelectMany(ws => ws.Skip(wave * 3).Take(3)).Select(p => (Task)Row("B5-queue", p.Client.StreamAsync(HttpMethod.Get, Draft(p.Workspace, p.Template), Rate.Unlimited))));
            await Task.Delay(150, Ct);
        }

        await Task.WhenAll(waves);
        var markRelease = run.Mark();

        // C: the holders read the rest at full speed; every admitted holder completes its whole body (no truncated success).
        holdRate.Value = double.PositiveInfinity;
        await Task.WhenAll(holds);

        // D: recovery once the reservations are released (exactly once: the hook's gate bytes and waiters return to zero).
        await Task.Delay(1000, Ct);
        var markD = run.Mark();
        for (var i = 0; i < 3; i++)
        {
            await Row("D-recovery-read", probes[2][i].Client.StreamAsync(HttpMethod.Get, Draft(probes[2][i].Workspace, probes[2][i].Template), Rate.Unlimited));
        }

        var view = await p2[8].Client.SendAsync(HttpMethod.Get, Draft(p2[8].Workspace, writeTemplate), null);
        await Row("D-recovery-write", p2[8].Client.StreamAsync(HttpMethod.Put, Draft(p2[8].Workspace, writeTemplate), Rate.Unlimited,
            TemplateKestrelKit.Bytes(body), new() { ["If-Match"] = view.ETag! }));
        await Task.Delay(2000, Ct);
        var markEnd = run.Mark();
        return new
        {
            marks = new { markA, markB, markSaturated, markRelease, markD, markEnd },
            heapBefore = run.LiveDistributionSince(markA, markB), heapSaturated = run.LiveDistributionSince(markB, markRelease),
            heapRecovery = run.LiveDistributionSince(markD, markEnd), mixed = mixed.Report(), rows,
        };
    }

    /// <summary>
    /// VP-1 at full scale, the statement-timeout measurement and ADM-10b (§3, Decisions E and §4.2, §4.3), on one seeded maximal
    /// page: 100 published versions of the largest legitimate size (SMAX-1's body, S = 10 763 000), seeded through the API
    /// (createTemplateDraft copies the published version) with a direct publish.
    /// </summary>
    private static async Task<object> MaximalPageAsync(Container run)
    {
        var body = TemplateSizeDerivationTests.MaximalBody();
        var (owner, ws) = await run.WorkspaceClientAsync();
        var (id, _) = await owner.MaximalDraftAsync(ws, body);
        var seed = Stopwatch.StartNew();
        await run.PublishDraftAsync(id);
        for (var i = 1; i < 100; i++)
        {
            Guard();
            var view = await owner.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{ws:D}/templates/{id:D}", null);
            var created = await owner.SendAsync(HttpMethod.Post, Draft(ws, id), null, new() { ["If-Match"] = view.ETag!, ["Idempotency-Key"] = $"t02-{Guid.NewGuid():N}" });
            Assert.Equal(201, created.Status);
            await run.PublishDraftAsync(id);
        }

        var seeded = new
        {
            seconds = seed.Elapsed.TotalSeconds,
            versions = await Admin.ScalarAsync<long>(run.Db, "SELECT count(*) FROM templates.template_versions WHERE template_id = $1 AND status = 'published'", id),
            sumS = await run.SumSizeAsync(id),
            fieldsBytes = await Admin.ScalarAsync<long>(run.Db, "SELECT pg_total_relation_size('templates.template_fields')"),
            databaseBytes = await Admin.ScalarAsync<long>(run.Db, "SELECT pg_database_size(current_database())"),
        };

        // Decision E: the page's size statement (the store's exact text) on the seeded data, three times (cached after the first).
        var sizeStatement = new List<object>();
        for (var i = 0; i < 3; i++)
        {
            sizeStatement.Add(await run.ExplainPageMeasureAsync(ws, id));
        }

        var reader = await run.MemberAsync(ws, "member");
        if (Environment.GetEnvironmentVariable("T02_PAGE2_ADM_ONLY") == "1")
        {
            return new { seeded, sizeStatement, adm = await CombinedAsync(run, body, ws, $"/api/v1/workspaces/{ws:D}/templates/{id:D}/versions?limit=100", owner, reader) };
        }

        var pagePath = $"/api/v1/workspaces/{ws:D}/templates/{id:D}/versions?limit=100";
        var newest = await Admin.ScalarAsync<Guid>(run.Db, "SELECT id FROM templates.template_versions WHERE template_id = $1 AND status = 'published' ORDER BY published_at DESC, id DESC LIMIT 1", id);

        // VP-1a: the maximal page at the OD-T02-20 reference client rate (≈ 3.6 MB/s; 3 600 000 B/s used, never raised).
        var m1 = run.Mark();
        var vp1 = await owner.StreamAsync(HttpMethod.Get, pagePath, new Rate(3_600_000));
        var vp1Heap = run.LiveDistributionSince(m1, run.Mark());

        // VP-1b: the single-version guarantee (FEAS-6): one maximal version at 64 KiB/s.
        var m2 = run.Mark();
        var single = await reader.StreamAsync(HttpMethod.Get, $"/api/v1/workspaces/{ws:D}/templates/{id:D}/versions/{newest:D}", new Rate(64 * 1024));
        var singleHeap = run.LiveDistributionSince(m2, run.Mark());

        // VP-1c: the maximal page at 64 KiB/s: cut by T_resp_max (accepted OD-T02-20 consequence), never a truncated success.
        var m3 = run.Mark();
        var slow = await reader.StreamAsync(HttpMethod.Get, pagePath, new Rate(64 * 1024));
        await Task.Delay(1000, Ct);
        var afterAbort = await reader.StreamAsync(HttpMethod.Get, pagePath, Rate.Unlimited); // recovery and server throughput
        var slowHeap = run.LiveDistributionSince(m3, run.Mark());

        // ADM-10b: two maximal pages at the reference rate ∥ four maximal writers ∥ Contacts ∥ sign-in, for the pages' duration.
        var adm = await CombinedAsync(run, body, ws, pagePath, owner, reader);
        return new { seeded, sizeStatement, vp1, vp1Heap, single, singleHeap, slow, afterAbort, slowHeap, adm };
    }

    private static async Task<object> CombinedAsync(Container run, byte[] body, Guid pageWorkspace, string pagePath, Client pageA, Client pageB)
    {
        var writers = new List<(Client Client, Guid Workspace, Guid Template, string Tag)>();
        for (var w = 0; w < 2; w++)
        {
            var (owner, ws) = await run.WorkspaceClientAsync();
            var member = await run.MemberAsync(ws, "member");
            foreach (var c in new[] { owner, member })
            {
                var (t, tag) = await c.TemplateAsync(ws);
                writers.Add((c, ws, t, tag));
            }
        }

        // Option 2 verification (T02_ADM_MIX=1): the two workloads that exceeded the option-1 factors (escape-heavy write,
        // k 8.71; ASCII read, k 4.78) run under the same contention: two escape-heavy writers and two ASCII-compact draft
        // readers, each a workspace owner of its own workspace.
        var mix = Environment.GetEnvironmentVariable("T02_ADM_MIX") == "1";
        var escapeBody = mix ? EscapeHeavyBody() : [];
        var escapeWriters = new List<(Client Client, Guid Workspace, Guid Template, string Tag)>();
        var asciiReaders = new List<(Client Client, Guid Workspace, Guid Template)>();
        if (mix)
        {
            for (var i = 0; i < 2; i++)
            {
                var (c, ws) = await run.WorkspaceClientAsync();
                var (t, tag) = await c.TemplateAsync(ws);
                escapeWriters.Add((c, ws, t, tag));
            }

            var ascii = Workloads.Build("ascii-compact");
            for (var i = 0; i < 2; i++)
            {
                var (c, ws) = await run.WorkspaceClientAsync();
                var (t, tag) = await c.TemplateAsync(ws);
                var put = await c.SendAsync(HttpMethod.Put, Draft(ws, t), TemplateKestrelKit.Bytes(ascii), new() { ["If-Match"] = tag });
                Assert.Equal(200, put.Status);
                asciiReaders.Add((c, ws, t));
            }
        }

        var contacts = new List<(Client Client, Guid Workspace)>();
        for (var i = 0; i < 4; i++)
        {
            contacts.Add(await run.WorkspaceClientAsync());
        }

        var signIns = new List<Client>();
        for (var i = 0; i < 4; i++)
        {
            signIns.Add(await run.SignedInClientAsync());
        }

        var stats = new Stats();
        var mark = run.Mark();
        using var done = new CancellationTokenSource();
        var pages = Task.WhenAll(pageA.StreamAsync(HttpMethod.Get, pagePath, new Rate(3_600_000)), pageB.StreamAsync(HttpMethod.Get, pagePath, new Rate(3_600_000)));
        var writeStop = 0;
        var load = new List<Task>();
        for (var w = 0; w < writers.Count; w++)
        {
            var index = w;
            load.Add(Task.Run(async () =>
            {
                var (client, ws, t, tag) = writers[index];
                while (!done.IsCancellationRequested)
                {
                    try
                    {
                        Guard();
                    }
                    catch (CalibrationStopException)
                    {
                        Interlocked.Exchange(ref writeStop, 1);
                        return;
                    }

                    var r = await client.SendAsync(HttpMethod.Put, Draft(ws, t), TemplateKestrelKit.Bytes(body), new() { ["If-Match"] = tag });
                    stats.Add("maximal-write", r);
                    tag = r.Status == 200 ? r.ETag ?? tag : tag;
                }
            }));
        }

        for (var w = 0; w < escapeWriters.Count; w++)
        {
            var index = w;
            load.Add(Task.Run(async () =>
            {
                var (client, ws, t, tag) = escapeWriters[index];
                while (!done.IsCancellationRequested)
                {
                    try
                    {
                        Guard();
                    }
                    catch (CalibrationStopException)
                    {
                        Interlocked.Exchange(ref writeStop, 1);
                        return;
                    }

                    var r = await client.SendAsync(HttpMethod.Put, Draft(ws, t), TemplateKestrelKit.Bytes(escapeBody), new() { ["If-Match"] = tag });
                    stats.Add("escape-heavy-write", r);
                    tag = r.Status == 200 ? r.ETag ?? tag : tag;
                }
            }));
        }

        foreach (var (client, ws, t) in asciiReaders)
        {
            load.Add(Task.Run(async () =>
            {
                while (!done.IsCancellationRequested)
                {
                    stats.Add("ascii-read", await client.SendAsync(HttpMethod.Get, Draft(ws, t), null));
                }
            }));
        }

        foreach (var (client, ws) in contacts)
        {
            load.Add(Task.Run(async () =>
            {
                while (!done.IsCancellationRequested)
                {
                    stats.Add("contacts-create", await client.SendAsync(HttpMethod.Post, $"/api/v1/workspaces/{ws:D}/contacts",
                        TemplateKestrelKit.Json(new { type = "person", displayName = "Synthetic", email = $"c{Guid.NewGuid():N}@example.test", locale = "tr" }), Key()));
                    stats.Add("contacts-list", await client.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{ws:D}/contacts?limit=50", null));
                }
            }));
        }

        foreach (var client in signIns)
        {
            load.Add(Task.Run(async () =>
            {
                while (!done.IsCancellationRequested)
                {
                    await client.RefreshCsrfAsync();
                    stats.Add("sign-in", await client.SendAsync(HttpMethod.Post, "/api/v1/auth/session", TemplateKestrelKit.Json(SessionBrowser.Login(client.Email!, SessionTestKit.Passphrase))));
                    stats.Add("session", await client.SendAsync(HttpMethod.Get, "/api/v1/auth/session", null));
                }
            }));
        }

        var pageResults = await pages;
        await done.CancelAsync();
        await Task.WhenAll(load);
        var window = run.LiveDistributionSince(mark, run.Mark());

        // Recovery: a maximal write and a maximal page at full speed are admitted once the load stops.
        await Task.Delay(1000, Ct);
        // The draft's current tag is read first (the writers' last tags are local to their loops).
        var (rc, rws, rt, _) = writers[0];
        var current = await rc.SendAsync(HttpMethod.Get, Draft(rws, rt), null);
        var recoveryWrite = await rc.SendAsync(HttpMethod.Put, Draft(rws, rt), TemplateKestrelKit.Bytes(body), new() { ["If-Match"] = current.ETag! });
        object? recoveryEscapeWrite = null;
        if (mix)
        {
            var (ec, ews, et, _) = escapeWriters[0];
            var escapeCurrent = await ec.SendAsync(HttpMethod.Get, Draft(ews, et), null);
            var r = await ec.SendAsync(HttpMethod.Put, Draft(ews, et), TemplateKestrelKit.Bytes(escapeBody), new() { ["If-Match"] = escapeCurrent.ETag! });
            recoveryEscapeWrite = new { r.Status, Code = CodeOf(r.Text) };
        }

        var recoveryPage = await pageA.StreamAsync(HttpMethod.Get, pagePath, Rate.Unlimited);
        return new
        {
            mix, pages = pageResults, window, stats = stats.Report(), writersStoppedByDiskGuard = writeStop == 1,
            recoveryWrite = new { recoveryWrite.Status, Code = CodeOf(recoveryWrite.Text) }, recoveryEscapeWrite, recoveryPage,
        };
    }

    private static string? CodeOf(string? problem)
    {
        if (problem is null || !problem.StartsWith('{'))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(problem);
            return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record StreamResult(
        int Status, string? Code, string? RetryAfter, double FirstByteMs, double TotalMs, long Bytes, long? ContentLength, bool Complete, string? Error);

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
        // T02_CALIBRATION_K_SET=extended (Decision B): the adversarial members, the newline-heavy help text (crlf-help, emitted
        // at about 2 × its stored size) and SMAX-1's largest legitimate body are added, each with its reads.
        var extended = Environment.GetEnvironmentVariable("T02_CALIBRATION_K_SET") == "extended";
        var set = new List<(string, int)>
        {
            ("late-failure", 2), ("late-problems-100-fields", 2), ("malformed-late", 2), ("duplicate-members", 2),
            ("ascii-compact", 1), ("fourbyte-compact", 1), ("bmp-escaped", 1), ("edge-w", 1), ("near-budget-padded", 1),
        };
        if (extended)
        {
            set.AddRange([("many-problems", 2), ("unknown-members", 2), ("repeated-known", 2), ("crlf-help", 1), ("smax", 1), ("escape-heavy", 1)]);
        }

        if (Environment.GetEnvironmentVariable("T02_CALIBRATION_K_ONLY") is { Length: > 0 } only)
        {
            set = [.. set.Where(w => w.Item1 == only)];
        }

        foreach (var (workload, rounds) in set)
        {
            var body = workload switch
            {
                "smax" => TemplateSizeDerivationTests.MaximalBody(),
                "escape-heavy" => EscapeHeavyBody(),
                _ => Workloads.Build(workload),
            };
            for (var round = 0; round < rounds; round++)
            {
                var baseLine = await run.QuietBaselineAsync();
                var mark = run.Mark();
                var statuses = await Task.WhenAll(clients.Select((c, i) => c.Client.SendAsync(HttpMethod.Put,
                    $"/api/v1/workspaces/{c.Workspace:D}/templates/{drafts[i].Id:D}/draft", Bytes(body), new() { ["If-Match"] = drafts[i].Tag })));
                var peak = run.PeakLiveSince(mark);
                var window = run.LiveDistributionSince(mark, long.MaxValue);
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
                    latencyMs = statuses.Max(static s => s.TotalMs), window,
                });

                if (statuses.All(static s => s.Status == 200) && workload is "ascii-compact" or "fourbyte-compact" or "bmp-escaped" or "edge-w" or "crlf-help" or "smax" or "escape-heavy")
                {
                    // Reads of the version just written (k relative to the size statement's S), twice.
                    var size = await run.SizeAsync(drafts[0].Id);
                    for (var read = 0; read < 2; read++)
                    {
                        var readBase = await run.QuietBaselineAsync();
                        var readMark = run.Mark();
                        var gets = await Task.WhenAll(clients.Select((c, i) => c.Client.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{c.Workspace:D}/templates/{drafts[i].Id:D}/draft", null)));
                        var readPeak = run.PeakLiveSince(readMark);
                        var readWindow = run.LiveDistributionSince(readMark, long.MaxValue);
                        results.Add(new
                        {
                            workload = "read-" + workload, round = read, s = size, emitted = gets.Max(static g => g.Bytes), concurrency,
                            statuses = gets.Select(static g => g.Status).ToArray(), baseLine = readBase, peak = readPeak,
                            perRequest = (readPeak - readBase) / concurrency, k = (double)(readPeak - readBase) / concurrency / size,
                            latencyMs = gets.Max(static g => g.TotalMs), window = readWindow,
                        });
                    }
                }
            }
        }

        return results;
    }

    /// <summary>
    /// A valid, stored newline- and escape-heavy version (Decision B): 100 fields with unique keys; every label, option value,
    /// option label and help text at its code-point limit in ASCII characters that JSON escapes (<c>"</c> in labels and options,
    /// line feeds in the help text), so each is emitted at twice its stored size and held as UTF-16 (two bytes per stored byte).
    /// </summary>
    private static byte[] EscapeHeavyBody()
    {
        static string Q(int n) => string.Concat(Enumerable.Repeat("\\\"", n)); // n escaped quotes in the JSON body
        var json = new StringBuilder("{\"fields\":[");
        for (var f = 0; f < 100; f++)
        {
            json.Append(f > 0 ? "," : "").Append("{\"fieldKey\":\"k").Append(f.ToString("D2", CultureInfo.InvariantCulture)).Append(new string('a', 77))
                .Append("\",\"label\":\"").Append(Q(160)).Append("\",\"helpText\":\"x").Append(string.Concat(Enumerable.Repeat("\\n", 1998))).Append("y\"")
                .Append(",\"isRequired\":true,\"position\":").Append(f.ToString(CultureInfo.InvariantCulture)).Append(",\"type\":\"single_choice\",\"config\":{\"schemaVersion\":1,\"options\":[");
            for (var o = 0; o < 100; o++)
            {
                json.Append(o > 0 ? "," : "").Append("{\"value\":\"").Append(o.ToString("D2", CultureInfo.InvariantCulture)).Append(Q(78))
                    .Append("\",\"label\":\"").Append(o.ToString("D2", CultureInfo.InvariantCulture)).Append(Q(158)).Append("\"}");
            }

            json.Append("]}}");
        }

        return Encoding.UTF8.GetBytes(json.Append("]}").ToString());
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

        // Option 2 verification (T02_ADM_MIX=1): the two workloads that exceeded the option-1 factors (escape-heavy write,
        // k 8.71; ASCII read, k 4.78) run under the same contention: two escape-heavy writers and two ASCII-compact draft
        // readers, each a workspace owner of its own workspace.
        var mix = Environment.GetEnvironmentVariable("T02_ADM_MIX") == "1";
        var escapeBody = mix ? EscapeHeavyBody() : [];
        var escapeWriters = new List<(Client Client, Guid Workspace, Guid Template, string Tag)>();
        var asciiReaders = new List<(Client Client, Guid Workspace, Guid Template)>();
        if (mix)
        {
            for (var i = 0; i < 2; i++)
            {
                var (c, ws) = await run.WorkspaceClientAsync();
                var (t, tag) = await c.TemplateAsync(ws);
                escapeWriters.Add((c, ws, t, tag));
            }

            var ascii = Workloads.Build("ascii-compact");
            for (var i = 0; i < 2; i++)
            {
                var (c, ws) = await run.WorkspaceClientAsync();
                var (t, tag) = await c.TemplateAsync(ws);
                var put = await c.SendAsync(HttpMethod.Put, Draft(ws, t), TemplateKestrelKit.Bytes(ascii), new() { ["If-Match"] = tag });
                Assert.Equal(200, put.Status);
                asciiReaders.Add((c, ws, t));
            }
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
        private readonly ConcurrentQueue<(long Ms, long Live, long Committed, long Available, long Allocated, long HeapAfterGc)> _heap = new();
        private readonly ConcurrentQueue<(long Ms, long Current, long Peak, long Rss, string Stat)> _cgroup = new();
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

            // Load generation only (synthetic accounts): the per-account sign-in quotas are raised like the route limits, so ADM-10b's
            // sign-in actors run the whole sign-in path (password verification included) instead of the quota refusal.
            foreach (var operation in new[] { "Register", "VerifyEmail", "ResendVerification", "SignIn", "GetBusinessCsrf", "SignInAccount", "SignInAccountClient" })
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
                        "cat /sys/fs/cgroup/memory.current /sys/fs/cgroup/memory.peak; grep VmRSS /proc/1/status; cut -d' ' -f1 /proc/uptime; grep -E '^(anon|file|kernel|sock|shmem) ' /sys/fs/cgroup/memory.stat | tr '\\n' ' '"]);
                    var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    var rss = long.Parse(lines[2].Split(':')[1].Trim().Split(' ')[0], CultureInfo.InvariantCulture) * 1024;
                    // The VM's uptime (ms): the same clock as the hook's Environment.TickCount64 inside the container, so the heap marks
                    // also delimit the cgroup windows.
                    var uptime = (long)(double.Parse(lines[3], CultureInfo.InvariantCulture) * 1000);
                    _cgroup.Enqueue((uptime, long.Parse(lines[0], CultureInfo.InvariantCulture), long.Parse(lines[1], CultureInfo.InvariantCulture), rss,
                        lines.Length > 4 ? lines[4].Trim() : ""));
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

                await Task.Delay(CgroupInterval);
            }
        }

        private static readonly int CgroupInterval = int.Parse(Environment.GetEnvironmentVariable("T02_CGROUP_MS") ?? "1000", CultureInfo.InvariantCulture);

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
                _heap.Enqueue((root.GetProperty("ms").GetInt64(), root.GetProperty("live").GetInt64(), root.GetProperty("committed").GetInt64(), root.GetProperty("available").GetInt64(),
                    root.GetProperty("allocated").GetInt64(), root.GetProperty("heapAfterLastGc").GetInt64()));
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

        public object LiveDistributionSince(long mark) => LiveDistributionSince(mark, long.MaxValue);

        /// <summary>
        /// The window [from, to] on the container's clock: live heap percentiles, peak committed and heap-after-GC, the allocation
        /// over the window, and the container's peak cgroup memory and RSS in the window.
        /// </summary>
        public object LiveDistributionSince(long from, long to)
        {
            ReadGc();
            var window = _heap.Where(h => h.Ms >= from && h.Ms <= to).ToArray();
            var live = window.Select(static h => h.Live).Order().ToArray();
            long P(double q) => live.Length == 0 ? 0 : live[Math.Min(live.Length - 1, (int)(q * live.Length))];
            return new
            {
                samples = live.Length, p50 = P(0.5), p95 = P(0.95), p99 = P(0.99), max = live.LastOrDefault(),
                committedMax = window.Select(static h => h.Committed).DefaultIfEmpty(0).Max(),
                heapAfterGcMax = window.Select(static h => h.HeapAfterGc).DefaultIfEmpty(0).Max(),
                allocated = window.Length == 0 ? 0 : window[^1].Allocated - window[0].Allocated,
                cgroupMax = _cgroup.Where(c => c.Ms >= from && c.Ms <= to).Select(static c => c.Current).DefaultIfEmpty(0).Max(),
                rssMax = _cgroup.Where(c => c.Ms >= from && c.Ms <= to).Select(static c => c.Rss).DefaultIfEmpty(0).Max(),
                cgroupSamples = _cgroup.Count(c => c.Ms >= from && c.Ms <= to),
            };
        }

        /// <summary>The raw sampler and cgroup series of this run, preserved for the evidence archive (synthetic data only).</summary>
        public async Task<object?> SaveRawAsync(string profile)
        {
            var directory = Environment.GetEnvironmentVariable("T02_CALIBRATION_RAW");
            if (directory is not { Length: > 0 })
            {
                return null;
            }

            Directory.CreateDirectory(directory);
            var stem = Path.Combine(directory, $"{profile}-{DateTimeOffset.UtcNow:yyyyMMddTHHmmss}");
            var gc = Path.Combine(Samples, "gc.jsonl");
            if (File.Exists(gc))
            {
                File.Copy(gc, stem + "-heap.jsonl", overwrite: false);
            }

            await File.WriteAllLinesAsync(stem + "-cgroup.jsonl", _cgroup.Select(static c => JsonSerializer.Serialize(new { c.Ms, c.Current, c.Peak, c.Rss, c.Stat })), Ct);

            // The API's warning, error and critical log entries (console format: a level line, then indented lines),
            // so that any 5xx of a run can be attributed afterwards. Synthetic data only.
            var keep = false;
            var entries = new List<string>();
            foreach (var line in (await Docker(["logs", Name], allowStderr: true)).Split('\n'))
            {
                if (line.Length >= 5 && line[4] == ':' && line[..4] is "info" or "dbug" or "trce" or "warn" or "fail" or "crit")
                {
                    keep = line[..4] is "warn" or "fail" or "crit";
                }

                if (keep)
                {
                    entries.Add(line);
                }
            }

            await File.WriteAllLinesAsync(stem + "-api-warnings.log", entries, Ct);
            return Path.GetFileName(stem);
        }

        public Task<long> SumSizeAsync(Guid templateId) => Admin.ScalarAsync<long>(Db, """
            SELECT coalesce(sum(octet_length(f.config::text) + octet_length(f.field_key) + octet_length(f.label) + coalesce(octet_length(f.help_text), 0)
                + octet_length(f.type) + 64), 0)::bigint
            FROM templates.template_fields f JOIN templates.template_versions v ON v.id = f.template_version_id
            WHERE v.template_id = $1 AND v.status = 'published'
            """, templateId);

        /// <summary>The page's size statement (TemplateStore.ListPublishedMeasuresAsync, first page, limit + 1 = 101) under EXPLAIN ANALYZE.</summary>
        public async Task<object> ExplainPageMeasureAsync(Guid workspaceId, Guid templateId)
        {
            var clock = Stopwatch.StartNew();
            var plan = await Admin.ScalarAsync<string>(Db, """
                EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)
                SELECT v.id, v.template_id, v.revision, false, v.version, v.published_at,
                       COALESCE((SELECT sum(octet_length(f.config::text) + octet_length(f.field_key) + octet_length(f.label)
                                            + COALESCE(octet_length(f.help_text), 0) + octet_length(f.type) + 64)
                                 FROM templates.template_fields f
                                 WHERE f.workspace_id = v.workspace_id AND f.template_version_id = v.id), 0)::bigint
                FROM templates.template_versions v
                WHERE v.workspace_id = $1 AND v.template_id = $2 AND v.status = 'published'
                  AND (NOT false OR (v.published_at, v.id) < ('1970-01-01'::timestamptz, '00000000-0000-0000-0000-000000000000'::uuid))
                ORDER BY v.published_at DESC, v.id DESC
                LIMIT 101
                """, workspaceId, templateId);
            var wall = clock.Elapsed.TotalMilliseconds;
            using var doc = JsonDocument.Parse(plan);
            var top = doc.RootElement[0];
            return new
            {
                executionMs = top.GetProperty("Execution Time").GetDouble(), planningMs = top.GetProperty("Planning Time").GetDouble(), wallMs = wall,
                sharedHit = top.GetProperty("Plan").GetProperty("Shared Hit Blocks").GetInt64(), sharedRead = top.GetProperty("Plan").GetProperty("Shared Read Blocks").GetInt64(),
            };
        }

        public Task<Client> SignedInClientAsync() => SignedInAsync();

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
            await Admin.ExecAsync(Db, "UPDATE templates.template_versions SET status = 'published', published_at = clock_timestamp(), name = (SELECT t.name FROM templates.templates t WHERE t.id = template_id) WHERE id = $1", draft);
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
            client.Email = email;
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

        /// <summary>The synthetic sign-in address (never written to the evidence).</summary>
        public string? Email { get; set; }

        /// <summary>A template whose draft holds <paramref name="body"/> (the draft's new tag).</summary>
        public async Task<(Guid Id, string Tag)> MaximalDraftAsync(Guid workspace, byte[] body)
        {
            var (id, tag) = await TemplateAsync(workspace);
            var put = await SendAsync(HttpMethod.Put, Draft(workspace, id), TemplateKestrelKit.Bytes(body), new() { ["If-Match"] = tag });
            Assert.True(put.Status == 200, $"maximal draft: {put.Status} {CodeOf(put.Text)}");
            return (id, put.ETag!);
        }

        /// <summary>
        /// One request whose response body is read at <paramref name="rate"/> (changeable while it streams) and counted, never
        /// kept: status, problem code, Retry-After, first byte, total time, bytes, and whether the body is complete (its declared
        /// length, or for a chunked body a normal end whose last byte closes the JSON document). A client cancellation is recorded.
        /// </summary>
        public async Task<StreamResult> StreamAsync(HttpMethod method, string path, Rate rate, HttpContent? content = null,
            Dictionary<string, string>? headers = null, CancellationToken cancel = default)
        {
            using var request = new HttpRequestMessage(method, path) { Content = content };
            request.Headers.Add("X-Forwarded-For", _peer);
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("Origin", TestApiHost.PortalOrigin);
            if (_cookies.Count > 0)
            {
                request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(static c => $"{c.Key}={c.Value}")));
            }

            if (_csrf is not null)
            {
                request.Headers.Add(CsrfOptions.HeaderName, _csrf);
            }

            foreach (var (name, value) in headers ?? [])
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(Ct, cancel);
            var clock = Stopwatch.StartNew();
            int status = 0;
            double firstByte = 0;
            long bytes = 0;
            long? length = null;
            string? code = null, retryAfter = null;
            byte last = 0;
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
                firstByte = clock.Elapsed.TotalMilliseconds;
                status = (int)response.StatusCode;
                length = response.Content.Headers.ContentLength;
                retryAfter = response.Headers.RetryAfter?.ToString();
                if (status != 200)
                {
                    var text = await response.Content.ReadAsStringAsync(linked.Token);
                    bytes = Encoding.UTF8.GetByteCount(text);
                    code = CodeOf(text);
                    return new StreamResult(status, code, retryAfter, firstByte, clock.Elapsed.TotalMilliseconds, bytes, length, true, null);
                }

                await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
                var buffer = new byte[16 * 1024];
                var started = clock.Elapsed;
                int read;
                while ((read = await stream.ReadAsync(buffer, linked.Token)) > 0)
                {
                    bytes += read;
                    last = buffer[read - 1];
                    var r = rate.Value;
                    if (!double.IsPositiveInfinity(r))
                    {
                        var due = started + TimeSpan.FromSeconds(bytes / r);
                        var wait = due - clock.Elapsed;
                        if (wait > TimeSpan.Zero)
                        {
                            await Task.Delay(wait, linked.Token);
                        }
                    }
                }

                var complete = length is { } l ? bytes == l : last == (byte)'}';
                return new StreamResult(status, null, retryAfter, firstByte, clock.Elapsed.TotalMilliseconds, bytes, length, complete, null);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
            {
                var kind = e is OperationCanceledException && cancel.IsCancellationRequested ? "ClientCancelled" : e.GetType().Name;
                return new StreamResult(status, code, retryAfter, firstByte, clock.Elapsed.TotalMilliseconds, bytes, length, false, kind);
            }
        }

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
                codes = all.Where(static r => r.Status >= 400).GroupBy(static r => $"{r.Status}:{CodeOf(r.Text)}").ToDictionary(static g => g.Key, static g => g.Count()),
                p50 = P(0.5), p95 = P(0.95), p99 = P(0.99), max = ms.LastOrDefault(),
            };
        });
    }
}
