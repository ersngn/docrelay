using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using DocRelay.BuildingBlocks.Infrastructure.Admission;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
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

    [Fact]
    public async Task CAL_L_fallbacks_by_reason_under_portal_like_load()
    {
        Assert.SkipUnless(Output is { Length: > 0 }, "opt-in calibration (set T02_CALIBRATION_PATH)");
        var seconds = int.Parse(Environment.GetEnvironmentVariable("T02_CALIBRATION_SECONDS") ?? "60", CultureInfo.InvariantCulture);
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(CAL_L_fallbacks_by_reason_under_portal_like_load), Unthrottled());
        var coalescer = kit.Host.Services.GetRequiredService<MembershipLookupCoalescer>();

        // Two workspaces: kit's own and a second one; four members each, a published template with a draft in each.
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

        var before = Enum.GetValues<LookupFallbackReason>().ToDictionary(static r => r, coalescer.FallbackCount);
        var queriesBefore = coalescer.Snapshot().UnderlyingQueries;
        var statuses = new ConcurrentDictionary<string, int>();
        var requests = 0L;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(actors.Select((a, index) => Task.Run(async () =>
        {
            var basePath = $"/api/v1/workspaces/{a.Workspace:D}/templates";
            while (!stop.IsCancellationRequested)
            {
                // A portal screen: four parallel GETs, then (one actor in four) a Contacts list beside them.
                var burst = new List<Task<Exchange>>
                {
                    a.Session.SendAsync(HttpMethod.Get, $"{basePath}/{a.Template:D}", null),
                    a.Session.SendAsync(HttpMethod.Get, $"{basePath}/{a.Template:D}/draft", null),
                    a.Session.SendAsync(HttpMethod.Get, $"{basePath}/{a.Template:D}/versions?limit=10", null),
                    a.Session.SendAsync(HttpMethod.Get, $"{basePath}?limit=20", null),
                };
                if (index % 4 == 0)
                {
                    burst.Add(a.Session.SendAsync(HttpMethod.Get, $"/api/v1/workspaces/{a.Workspace:D}/contacts?limit=50", null));
                }

                foreach (var exchange in await Task.WhenAll(burst))
                {
                    using (exchange)
                    {
                        statuses.AddOrUpdate(exchange.Response is null ? "transport" : ((int)exchange.Response.StatusCode).ToString(CultureInfo.InvariantCulture), 1, static (_, n) => n + 1);
                        Interlocked.Increment(ref requests);
                    }
                }
            }
        }, Ct)));

        var record = new
        {
            row = "CAL-L", at = DateTimeOffset.UtcNow, seconds = clock.Elapsed.TotalSeconds, actors = actors.Count, requests, statuses,
            underlyingQueries = coalescer.Snapshot().UnderlyingQueries - queriesBefore,
            fallbacks = Enum.GetValues<LookupFallbackReason>().ToDictionary(static r => r.ToString(), r => coalescer.FallbackCount(r) - before[r]),
            settings = "test-only admission values (TemplateTestKit.AdmissionSettings); lookup bounds at their provisional defaults",
        };
        await File.AppendAllTextAsync(Output!, JsonSerializer.Serialize(record) + "\n", Ct);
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
        await Identity.Admin.ExecAsync(kit.Host.Db, "UPDATE templates.template_versions SET status = 'published', published_at = now() WHERE id = $1", draft);
        await Identity.Admin.ExecAsync(kit.Host.Db, "UPDATE templates.templates SET status = 'published', current_published_version_id = $2 WHERE id = $1", id, draft);
        using var view = await owner.SendAsync(HttpMethod.Get, $"{basePath}/{id:D}", null);
        using var next = await owner.SendAsync(HttpMethod.Post, $"{basePath}/{id:D}/draft", null,
            new Dictionary<string, string> { ["If-Match"] = view.Response!.Headers.ETag!.ToString(), ["Idempotency-Key"] = TemplateTestKit.NewKey() });
        Assert.Equal(System.Net.HttpStatusCode.Created, next.Response!.StatusCode);
        return id;
    }
}
