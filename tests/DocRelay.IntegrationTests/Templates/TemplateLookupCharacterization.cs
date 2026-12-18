using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using DocRelay.BuildingBlocks.Infrastructure.Admission;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DocRelay.IntegrationTests.Templates.TemplateKestrelKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T02-T01 calibration, in process on real Kestrel (opt-in, skipped unless <c>T02_CALIBRATION_PATH</c> is set): the lookup
/// fallback counts and the lane timing live in the process (no metric is exported), so they are read here rather than from
/// the container. CAL-L (design §22.13): fallback counts by reason under portal-like parallel GETs beside writes and Contacts
/// traffic. RES-1 with k = 1 (§22.8, §22.13): one non-member account timing its own requests that name workspace X, with X
/// idle and with X's members active. Characterization only: never evidence for SR-m2 item 6, never an approved threshold.
/// Test-only admission values; synthetic accounts and data.
/// </summary>
public sealed class TemplateLookupCharacterization(PostgresFixture fixture)
{
    private static readonly string? Output = Environment.GetEnvironmentVariable("T02_CALIBRATION_PATH");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string?> Unthrottled() => new()
    {
        ["Contacts:RateLimits:CreateContact:PermitLimit"] = "1000000",
        ["Contacts:RateLimits:ListContacts:PermitLimit"] = "1000000",
        ["Templates:RateLimits:GetTemplateDraft:PermitLimit"] = "1000000",
        ["Templates:RateLimits:GetTemplateVersion:PermitLimit"] = "1000000",
        ["Templates:RateLimits:ListTemplateVersions:PermitLimit"] = "1000000",
        ["Templates:RateLimits:ReplaceTemplateFields:PermitLimit"] = "1000000",
        ["Templates:RateLimits:GetTemplate:PermitLimit"] = "1000000",
        ["Templates:RateLimits:ListTemplates:PermitLimit"] = "1000000",
    };

    /// <summary>
    /// CAL-L and decision D: fallbacks by reason and the exact source of every 429, for two per-principal request schedules:
    /// "burst" (a portal screen fires its four GETs at once, two of them gated) and "bounded" (the ungated GETs in parallel,
    /// at most one gated read in flight per principal). A test-only decorator of the admission port counts every outcome by
    /// kind (bytes, metadata slot, dispatch slot); statuses are counted per route.
    /// </summary>
    [Fact]
    public async Task CAL_L_fallbacks_by_reason_under_portal_like_load()
    {
        Assert.SkipUnless(Output is { Length: > 0 }, "opt-in calibration (set T02_CALIBRATION_PATH)");
        var seconds = int.Parse(Environment.GetEnvironmentVariable("T02_CALIBRATION_SECONDS") ?? "60", CultureInfo.InvariantCulture);
        foreach (var schedule in new[] { "burst", "bounded" })
        {
            var outcomes = new ConcurrentDictionary<string, int>();
            await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(CAL_L_fallbacks_by_reason_under_portal_like_load) + schedule, Unthrottled(),
                afterComposition: s => CountingAdmission.Install(s, outcomes));
            var coalescer = kit.Host.Services.GetRequiredService<MembershipLookupCoalescer>();
            var actors = await ActorsAsync(kit);
            outcomes.Clear();
            var before = Enum.GetValues<LookupFallbackReason>().ToDictionary(static r => r, coalescer.FallbackCount);
            var queriesBefore = coalescer.Snapshot().UnderlyingQueries;
            var statuses = new ConcurrentDictionary<string, int>();
            var requests = 0L;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            var clock = Stopwatch.StartNew();

            async Task<Exchange> Send(Session session, string route, string path)
            {
                var exchange = await session.SendAsync(HttpMethod.Get, path, null);
                var status = exchange.Response is null ? "transport" : ((int)exchange.Response.StatusCode).ToString(CultureInfo.InvariantCulture);
                statuses.AddOrUpdate(route + ":" + status, 1, static (_, n) => n + 1);
                Interlocked.Increment(ref requests);
                return exchange;
            }

            await Task.WhenAll(actors.Select((a, index) => Task.Run(async () =>
            {
                var basePath = $"/api/v1/workspaces/{a.Workspace:D}/templates";
                while (!stop.IsCancellationRequested)
                {
                    var ungated = new List<Task<Exchange>>
                    {
                        Send(a.Session, "getTemplate", $"{basePath}/{a.Template:D}"),
                        Send(a.Session, "listTemplates", $"{basePath}?limit=20"),
                    };
                    if (index % 4 == 0)
                    {
                        ungated.Add(Send(a.Session, "listContacts", $"/api/v1/workspaces/{a.Workspace:D}/contacts?limit=50"));
                    }

                    var gated = new List<Exchange>();
                    if (schedule == "burst")
                    {
                        gated.AddRange(await Task.WhenAll(
                            Send(a.Session, "getTemplateDraft", $"{basePath}/{a.Template:D}/draft"),
                            Send(a.Session, "listTemplateVersions", $"{basePath}/{a.Template:D}/versions?limit=10")));
                    }
                    else
                    {
                        gated.Add(await Send(a.Session, "getTemplateDraft", $"{basePath}/{a.Template:D}/draft"));
                        gated.Add(await Send(a.Session, "listTemplateVersions", $"{basePath}/{a.Template:D}/versions?limit=10"));
                    }

                    foreach (var exchange in gated.Concat(await Task.WhenAll(ungated)))
                    {
                        exchange.Dispose();
                    }
                }
            }, Ct)));

            var record = new
            {
                row = "CAL-L", schedule, at = DateTimeOffset.UtcNow, seconds = clock.Elapsed.TotalSeconds, actors = actors.Count, requests,
                statuses = new SortedDictionary<string, int>(statuses), admissionOutcomes = new SortedDictionary<string, int>(outcomes),
                underlyingQueries = coalescer.Snapshot().UnderlyingQueries - queriesBefore,
                fallbacks = Enum.GetValues<LookupFallbackReason>().ToDictionary(static r => r.ToString(), r => coalescer.FallbackCount(r) - before[r]),
                settings = "test-only admission values (TemplateTestKit.AdmissionSettings); slot and lookup bounds at their provisional defaults",
            };
            await File.AppendAllTextAsync(Output!, JsonSerializer.Serialize(record) + "\n", Ct);
        }
    }

    /// <summary>Two workspaces; an owner and three members each; a published template with an open draft per workspace.</summary>
    private static async Task<List<(Session Session, Guid Workspace, Guid Template)>> ActorsAsync(TemplateKestrelKit kit)
    {
        var actors = new List<(Session Session, Guid Workspace, Guid Template)>();
        var second = await SignedInAsync(kit.Host);
        Guid secondWorkspace;
        using (var created = await second.SendAsync(HttpMethod.Post, "/api/v1/workspaces", Json(Workspaces.WorkspaceTestKit.Body()),
            new Dictionary<string, string> { ["Idempotency-Key"] = Workspaces.WorkspaceTestKit.NewKey() }))
        {
            secondWorkspace = (await created.Response!.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        }

        foreach (var (owner, workspace) in new[] { (kit.Owner, kit.WorkspaceId), (second, secondWorkspace) })
        {
            var template = await PublishedWithDraftAsync(kit, owner, workspace);
            actors.Add((owner, workspace, template));
            for (var i = 0; i < 3; i++)
            {
                var member = await SignedInAsync(kit.Host);
                await Workspaces.WorkspaceFixtures.AddMemberAsync(kit.Host.Db, workspace, member.UserId, i == 0 ? "admin" : "member");
                actors.Add((member, workspace, template));
            }
        }

        return actors;
    }

    /// <summary>Test-only decorator of the admission port: counts every outcome by kind (never changes one).</summary>
    internal sealed class CountingAdmission(ResourceAdmissionGate inner, ConcurrentDictionary<string, int> outcomes) : BuildingBlocks.Application.Admission.IResourceAdmission
    {
        public static void Install(IServiceCollection services, ConcurrentDictionary<string, int> outcomes) =>
            services.Replace(ServiceDescriptor.Singleton<BuildingBlocks.Application.Admission.IResourceAdmission>(sp =>
                new CountingAdmission(sp.GetRequiredService<ResourceAdmissionGate>(), outcomes)));

        public bool IsConfigured(string pool) => inner.IsConfigured(pool);

        public async ValueTask<(BuildingBlocks.Application.Admission.AdmissionOutcome Outcome, BuildingBlocks.Application.Admission.IAdmissionReservation? Reservation)> AcquireAsync(
            BuildingBlocks.Application.Admission.AdmissionRequest request, CancellationToken cancellationToken)
        {
            var result = await inner.AcquireAsync(request, cancellationToken).ConfigureAwait(false);
            outcomes.AddOrUpdate($"bytes:{(request.Key.IsUnattributed ? "U" : "W")}:{result.Outcome}", 1, static (_, n) => n + 1);
            return result;
        }

        public async ValueTask<(BuildingBlocks.Application.Admission.AdmissionOutcome Outcome, IDisposable? Slot)> AcquireTransactionSlotAsync(
            string pool, string principalKey, BuildingBlocks.Application.Admission.AccountingKey key, BuildingBlocks.Application.Admission.SlotKind kind,
            CancellationToken cancellationToken)
        {
            var before = inner.Snapshot(pool);
            var result = await inner.AcquireTransactionSlotAsync(pool, principalKey, key, kind, cancellationToken).ConfigureAwait(false);
            outcomes.AddOrUpdate($"slot:{kind}:{(key.IsUnattributed ? "U" : "W")}:{result.Outcome}", 1, static (_, n) => n + 1);
            if (result.Outcome == BuildingBlocks.Application.Admission.AdmissionOutcome.RejectedOwnCap)
            {
                // The state just before the refused call (unlocked read: indicative): which own bound was at its limit.
                var holdersAndWaiters = before.PrincipalSlotHoldersAndWaiters.GetValueOrDefault(principalKey);
                var principalMetadata = before.PrincipalMetadataSlots.GetValueOrDefault(principalKey);
                var workspaceMetadata = key.VerifiedWorkspace is { } w ? before.WorkspaceMetadataSlots.GetValueOrDefault(w) : -1;
                outcomes.AddOrUpdate($"refused:{kind}:principalSlotsHeldOrWaiting={holdersAndWaiters}:principalMetadataHeld={principalMetadata}:workspaceMetadataHeld={workspaceMetadata}",
                    1, static (_, n) => n + 1);
            }

            return result;
        }
    }

    [Fact]
    public async Task RES_1_k1_a_non_member_timing_its_own_requests_naming_X()
    {
        Assert.SkipUnless(Output is { Length: > 0 }, "opt-in calibration (set T02_CALIBRATION_PATH)");
        var samples = int.Parse(Environment.GetEnvironmentVariable("T02_CALIBRATION_SAMPLES") ?? "300", CultureInfo.InvariantCulture);
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(RES_1_k1_a_non_member_timing_its_own_requests_naming_X), Unthrottled());
        var template = await PublishedWithDraftAsync(kit, kit.Owner, kit.WorkspaceId);
        var members = new List<Session>();
        for (var i = 0; i < 6; i++)
        {
            var member = await SignedInAsync(kit.Host);
            await Workspaces.WorkspaceFixtures.AddMemberAsync(kit.Host.Db, kit.WorkspaceId, member.UserId, "member");
            members.Add(member);
        }

        var outsider = await SignedInAsync(kit.Host);
        var path = $"{kit.Path}/{template:D}/draft";

        async Task<object> MeasureAsync(string condition)
        {
            var ms = new List<double>(samples);
            var statuses = new Dictionary<int, int>();
            for (var i = 0; i < samples; i++)
            {
                var clock = Stopwatch.StartNew();
                using var exchange = await outsider.SendAsync(HttpMethod.Get, path, null);
                ms.Add(clock.Elapsed.TotalMilliseconds);
                var status = exchange.Response is null ? 0 : (int)exchange.Response.StatusCode;
                statuses[status] = statuses.GetValueOrDefault(status) + 1;
            }

            ms.Sort();
            double P(double q) => ms[Math.Min(ms.Count - 1, (int)(q * ms.Count))];
            return new { condition, samples, statuses, p10 = P(0.10), p50 = P(0.50), p90 = P(0.90), p95 = P(0.95), p99 = P(0.99), max = ms[^1] };
        }

        var idle = await MeasureAsync("X idle");
        using var stop = new CancellationTokenSource();
        var load = members.Select(m => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var exchange = await m.SendAsync(HttpMethod.Get, path, null);
            }
        }, Ct)).ToList();
        var active = await MeasureAsync("X's members active (6 members, continuous draft reads)");
        await stop.CancelAsync();
        await Task.WhenAll(load);

        var record = new
        {
            row = "RES-1 k=1", at = DateTimeOffset.UtcNow, results = new[] { idle, active },
            note = "loopback, in-process host on the development machine; characterization only (never SR-m2 item 6 evidence)",
        };
        await File.AppendAllTextAsync(Output!, JsonSerializer.Serialize(record) + "\n", Ct);
    }

    /// <summary>
    /// RES-1 coordinated (design §22.13; owner closeout): k = 0, 9, 12, 16 non-member accounts continuously naming workspace X,
    /// with U held by ⌊(U_cap − R_top) ÷ P_u⌋ + 1 = 2 principals (test-only values: U_cap 240, R_top 112, P_u 120 MiB), while
    /// four of X's members read X's draft continuously: X's members' statuses, fallbacks by reason and latency; the
    /// attackers' own latency (the lane timing signal). Characterization only; never a passing fairness assertion.
    /// </summary>
    [Fact]
    public async Task RES_1_coordinated_accounts_naming_X_with_U_held()
    {
        Assert.SkipUnless(Output is { Length: > 0 }, "opt-in calibration (set T02_CALIBRATION_PATH)");
        var seconds = int.Parse(Environment.GetEnvironmentVariable("T02_CALIBRATION_SECONDS") ?? "30", CultureInfo.InvariantCulture);
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(RES_1_coordinated_accounts_naming_X_with_U_held), Unthrottled());
        var coalescer = kit.Host.Services.GetRequiredService<MembershipLookupCoalescer>();
        var template = await PublishedWithDraftAsync(kit, kit.Owner, kit.WorkspaceId);
        var path = $"{kit.Path}/{template:D}/draft";
        var members = new List<Session> { kit.Owner };
        for (var i = 0; i < 3; i++)
        {
            var member = await SignedInAsync(kit.Host);
            await Workspaces.WorkspaceFixtures.AddMemberAsync(kit.Host.Db, kit.WorkspaceId, member.UserId, "member");
            members.Add(member);
        }

        var attackers = new List<Session>();
        for (var i = 0; i < 16; i++)
        {
            attackers.Add(await SignedInAsync(kit.Host));
        }

        var admission = kit.Host.Services.GetRequiredService<BuildingBlocks.Application.Admission.IResourceAdmission>();
        var holders = new List<IDisposable>();
        for (var i = 0; i < 2; i++)
        {
            var (outcome, held) = await admission.AcquireAsync(new BuildingBlocks.Application.Admission.AdmissionRequest(
                "templates", $"u-holder-{i}", BuildingBlocks.Application.Admission.AccountingKey.Unattributed, 120L << 20), Ct);
            Assert.Equal(BuildingBlocks.Application.Admission.AdmissionOutcome.Granted, outcome);
            holders.Add(held!);
        }

        try
        {
            foreach (var k in new[] { 0, 9, 12, 16 })
            {
                var before = Enum.GetValues<LookupFallbackReason>().ToDictionary(static r => r, coalescer.FallbackCount);
                var memberMs = new ConcurrentQueue<double>();
                var attackerMs = new ConcurrentQueue<double>();
                var memberStatuses = new ConcurrentDictionary<int, int>();
                var attackerStatuses = new ConcurrentDictionary<int, int>();
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));

                async Task Loop(Session session, ConcurrentQueue<double> ms, ConcurrentDictionary<int, int> statuses)
                {
                    while (!stop.IsCancellationRequested)
                    {
                        var clock = Stopwatch.StartNew();
                        using var exchange = await session.SendAsync(HttpMethod.Get, path, null);
                        ms.Enqueue(clock.Elapsed.TotalMilliseconds);
                        statuses.AddOrUpdate(exchange.Response is null ? 0 : (int)exchange.Response.StatusCode, 1, static (_, n) => n + 1);
                    }
                }

                await Task.WhenAll(members.Select(m => Task.Run(() => Loop(m, memberMs, memberStatuses), Ct))
                    .Concat(attackers.Take(k).Select(a => Task.Run(() => Loop(a, attackerMs, attackerStatuses), Ct))));

                static object Dist(IEnumerable<double> values)
                {
                    var v = values.Order().ToArray();
                    double P(double q) => v.Length == 0 ? 0 : v[Math.Min(v.Length - 1, (int)(q * v.Length))];
                    return new { n = v.Length, p50 = P(0.5), p90 = P(0.9), p95 = P(0.95), p99 = P(0.99), max = v.Length == 0 ? 0 : v[^1] };
                }

                var record = new
                {
                    row = "RES-1 coordinated", k, seconds, uHeldBy = 2, at = DateTimeOffset.UtcNow,
                    members = new { statuses = new SortedDictionary<int, int>(memberStatuses), latencyMs = Dist(memberMs) },
                    attackers = new { statuses = new SortedDictionary<int, int>(attackerStatuses), latencyMs = Dist(attackerMs) },
                    fallbacks = Enum.GetValues<LookupFallbackReason>().ToDictionary(static r => r.ToString(), r => coalescer.FallbackCount(r) - before[r]),
                    note = "in process, loopback; test-only admission values; characterization only (accepted development-only residual M-1/m-1)",
                };
                await File.AppendAllTextAsync(Output!, JsonSerializer.Serialize(record) + "\n", Ct);
            }
        }
        finally
        {
            holders.ForEach(static h => h.Dispose());
        }
    }

    /// <summary>A template with 10 fields, its draft published, and a new open draft.</summary>
    private static async Task<Guid> PublishedWithDraftAsync(TemplateKestrelKit kit, Session owner, Guid workspace)
    {
        var basePath = $"/api/v1/workspaces/{workspace:D}/templates";
        var fields = Enumerable.Range(0, 10).Select(static i => TemplateTestKit.Field($"f{i}", i)).ToArray();
        Guid id;
        using (var created = await owner.SendAsync(HttpMethod.Post, basePath,
            Bytes(System.Text.Encoding.UTF8.GetBytes(TemplateTestKit.CreateBody("Characterization", null, fields))),
            new Dictionary<string, string> { ["Idempotency-Key"] = TemplateTestKit.NewKey() }))
        {
            id = (await created.Response!.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        }

        var draft = await Identity.Admin.ScalarAsync<Guid>(kit.Host.Db, "SELECT id FROM templates.template_versions WHERE template_id = $1 AND status = 'draft'", id);
        await Identity.Admin.ExecAsync(kit.Host.Db, "UPDATE templates.template_versions SET status = 'published', published_at = now(), name = (SELECT t.name FROM templates.templates t WHERE t.id = template_id) WHERE id = $1", draft);
        await Identity.Admin.ExecAsync(kit.Host.Db, "UPDATE templates.templates SET status = 'published', current_published_version_id = $2 WHERE id = $1", id, draft);
        using var view = await owner.SendAsync(HttpMethod.Get, $"{basePath}/{id:D}", null);
        using var next = await owner.SendAsync(HttpMethod.Post, $"{basePath}/{id:D}/draft", null,
            new Dictionary<string, string> { ["If-Match"] = view.Response!.Headers.ETag!.ToString(), ["Idempotency-Key"] = TemplateTestKit.NewKey() });
        Assert.Equal(System.Net.HttpStatusCode.Created, next.Response!.StatusCode);
        return id;
    }
}
