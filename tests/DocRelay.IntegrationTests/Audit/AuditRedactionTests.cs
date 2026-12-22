using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using DocRelay.Audit.Contracts;
using DocRelay.IntegrationTests.Contacts;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Templates;
using DocRelay.IntegrationTests.Workspaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DocRelay.IntegrationTests.Audit;

/// <summary>
/// U01-T03 RX-1 / API-26 (U01 design §1 criterion 2, §8 RX-1; OD-U01-7): synthetic sentinels in every field the audit producers
/// handle (workspace name, contact name, email and external reference, template name and description, field keys, labels and
/// help texts, choice option values and labels, and the idempotency keys), including the producers' 400, 409 and 5xx paths, and
/// in every filter of <c>listActivity</c>, plus sentinel-valued fields of refused <c>AuditRequested</c> payloads. The production API and the real Worker log at Trace (so Debug is included; Microsoft.AspNetCore at its shipped
/// Warning) with the EF Core command logs on. No sentinel may appear in an audit row, an audit event payload, an audit delivery
/// job or inbox row, a successful list response, a 4xx or 5xx problem body, or any log message, structured field, exception or
/// scope. Every sentinel contains <see cref="Marker"/>, so a partial copy is found too; an encoded copy (base64, hex, URL
/// encoding) would not be (a known limit of a text scan). Synthetic data only.
/// </summary>
public sealed class AuditRedactionTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Marker = "qavrix";
    private const string WorkspaceName = "Sentinel Studio Qavrix";
    private const string Renamed = "Sentinel Renamed Qavrix";
    private const string ContactName = "Sentinelname Qavrix";
    private const string ContactEmail = "sentinel.qavrix@example.test";
    private const string ContactRef = "SENTINEL-QAVRIX-REF";
    private const string TemplateName = "Sentinel Template Qavrix";
    private const string TemplateDescription = "Sentinel description qavrix";
    private const string FieldKey = "sentinel_qavrix";
    private const string FieldLabel = "Sentinel label Qavrix";
    private const string HelpText = "Sentinel help text qavrix";
    private const string KeyPrefix = "u01-sentinel-qavrix-";

    /// <summary>A well-formed action code that passes validation and reaches the database as a query parameter.</summary>
    private const string ActionFilter = "sentinel.qavrix";

    private static readonly string[] Codes =
    [
        "contact.archived", "contact.created", "contact.restored", "contact.updated", "template.archived", "template.created",
        "template.draft_created", "template.duplicated", "template.fields_replaced", "template.metadata_updated", "template.published",
        "workspace.created", "workspace.settings_updated", "workspace.updated",
    ];

    private readonly EventCapture _apiLogs = new();
    private readonly EventCapture _workerLogs = new();
    private readonly ScopeCapture _scopes = new();
    private AuditTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var settings = TemplateTestKit.AdmissionSettings();
        settings["Logging:LogLevel:Default"] = "Trace";
        settings["Logging:LogLevel:Microsoft.AspNetCore"] = ShippedAspNetCoreLevel();
        _kit = await AuditTestKit.CreateAsync(fixture, nameof(AuditRedactionTests), services =>
        {
            services.RemoveAll<ILoggerProvider>(); // the captures are the only sinks (no Trace output on the console)
            services.AddSingleton<ILoggerProvider>(_apiLogs);
            services.AddSingleton<ILoggerProvider>(_scopes);
        }, settings);
    }

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    /// <summary>
    /// The API's shipped level for <c>Microsoft.AspNetCore</c> (read, not assumed; design D-16 pattern). That category is the only
    /// one below Trace here; at Information it would log the request line with the caller's own query string.
    /// </summary>
    private static string ShippedAspNetCoreLevel()
    {
        using var shipped = JsonDocument.Parse(File.ReadAllText(Path.Combine(PostgresFixture.RepositoryRoot(), "src", "Hosts", "DocRelay.Api", "appsettings.json")));
        var level = shipped.RootElement.GetProperty("Logging").GetProperty("LogLevel").GetProperty("Microsoft.AspNetCore").GetString()!;
        Assert.Equal("Warning", level);
        return level;
    }

    /// <summary>
    /// RX-1, success path: every emitter runs through the real API with sentinel inputs (all 14 catalog actions are recorded) and
    /// the real Worker records them; the rows, the event payloads, the audit delivery jobs and inbox rows, every list page and every
    /// log line carry identifiers and allow-listed codes only.
    /// </summary>
    [Fact]
    public async Task RX_1_producer_inputs_never_reach_audit_rows_events_list_responses_or_logs()
    {
        var worker = CaptureWorker();
        var browser = _kit.Owner.Browser;

        // W01: a second workspace with a sentinel name and idempotency key.
        Guid second;
        using (var created = await WorkspaceTestKit.CreateAsync(browser, KeyPrefix + "w01", WorkspaceTestKit.Body(WorkspaceName)))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            second = await WorkspaceTestKit.CreatedIdAsync(created);
        }

        // W02: rename to a sentinel; a settings change (no free text in that body).
        using (var renamed = await _kit.Settings.PatchAsync(browser, new Dictionary<string, object?> { ["name"] = Renamed }, await _kit.Settings.TagAsync(browser)))
        {
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        }

        using (var settings = await _kit.Settings.PatchSettingsAsync(browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" },
            await _kit.Settings.SettingsTagAsync(browser)))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        await ContactsAsync(browser);
        await TemplatesAsync(browser);
        var failures = await ProducerFailuresAsync(browser);

        await DrainAsync(worker);

        Assert.Equal(Codes, await Admin.ColumnAsync<string>(_kit.Db, "SELECT DISTINCT action_code FROM audit.audit_events ORDER BY 1"));
        var stored = new List<(string Where, string Text)>
        {
            ("audit rows", await TextAsync("SELECT row_to_json(a)::text FROM audit.audit_events a")),
            ("audit event payloads", await TextAsync($"SELECT row_to_json(m)::text FROM messaging.outbox_messages m WHERE event_type = '{AuditRequested.Name}'")),
            ("audit delivery jobs", await TextAsync("SELECT row_to_json(j)::text FROM messaging.jobs j WHERE idempotency_key LIKE '%:audit.recorder'")),
            ("audit inbox rows", await TextAsync("SELECT row_to_json(i)::text FROM messaging.inbox_messages i WHERE consumer = 'audit.recorder'")),
        };
        Assert.All(stored, static s => Assert.NotEmpty(s.Text)); // otherwise the scan would prove nothing
        stored.AddRange(failures);

        var listed = 0;
        foreach (var workspace in new[] { _kit.WorkspaceId, second })
        {
            var (pages, items) = await PagesAsync(browser, workspace);
            stored.AddRange(pages);
            listed += items;
        }

        Assert.Equal(await _kit.AuditCountAsync(), listed); // every recorded row was served and scanned
        AssertNoSentinel(stored.Concat(LogTexts()));
        AssertLiveCapture(worker: true);
    }

    /// <summary>
    /// RX-1, failure paths: <c>listActivity</c> 4xx answers to sentinel filters (validation, cursor, role, outsider, anonymous) and a
    /// 5xx with a sentinel filter at the database (test-only privilege fault); and refused <c>AuditRequested</c> payloads whose
    /// action, resource type, outcome, reason code or extra property is a sentinel, plus an unreadable one, dead-letter through
    /// the real Worker. Problem bodies, delivery jobs and logs carry no sentinel; nothing is recorded.
    /// </summary>
    [Fact]
    public async Task RX_1_failure_paths_echo_no_sentinel_in_problems_jobs_or_logs()
    {
        var worker = CaptureWorker();
        await DrainAsync(worker);
        var before = await _kit.AuditCountAsync();
        var bodies = new List<(string Where, string Text)>();
        var owner = _kit.Owner.Browser;

        foreach (var (query, status) in new (string Query, HttpStatusCode Status)[]
        {
            ("?cursor=SentinelCursorQavrix", HttpStatusCode.BadRequest),
            ("?from=SentinelFromQavrix", HttpStatusCode.BadRequest),
            ("?to=SentinelToQavrix", HttpStatusCode.BadRequest),
            ("?resourceId=SentinelResourceQavrix", HttpStatusCode.BadRequest),
            ("?collectionId=SentinelCollectionQavrix", HttpStatusCode.BadRequest),
            ("?action=Sentinel-Qavrix", HttpStatusCode.BadRequest),
            ("?limit=qavrix", HttpStatusCode.BadRequest),
            ($"?action={ActionFilter}", HttpStatusCode.OK),
        })
        {
            using var response = await _kit.ListAsync(owner, query);
            Assert.Equal(status, response.StatusCode);
            bodies.Add(($"owner {query}", await response.Content.ReadAsStringAsync(Ct)));
        }

        var viewer = await _kit.Settings.MemberAsync("viewer");
        var (outsider, _) = await _kit.Settings.OtherWorkspaceAsync();
        var anonymous = await SessionBrowser.OpenAsync(_kit.Host);
        foreach (var (who, browser, status) in new (string Who, SessionBrowser Browser, HttpStatusCode Status)[]
        {
            ("viewer", viewer.Browser, HttpStatusCode.Forbidden),
            ("outsider", outsider.Browser, HttpStatusCode.NotFound),
            ("anonymous", anonymous, HttpStatusCode.Unauthorized),
        })
        {
            using var response = await _kit.ListAsync(browser, $"?action={ActionFilter}&cursor=SentinelCursorQavrix");
            Assert.Equal(status, response.StatusCode);
            bodies.Add(($"{who} problem", await response.Content.ReadAsStringAsync(Ct)));
        }

        // 5xx: the read reaches the database with the sentinel filter as a parameter and fails there (test-only revoke, restored).
        var beforeFault = _apiLogs.Events.Count;
        await Admin.ExecAsync(_kit.Db, "REVOKE SELECT ON audit.audit_events FROM docrelay_app");
        try
        {
            using var fault = await _kit.ListAsync(owner, $"?action={ActionFilter}");
            Assert.Equal(HttpStatusCode.InternalServerError, fault.StatusCode);
            bodies.Add(("5xx problem", await fault.Content.ReadAsStringAsync(Ct)));
        }
        finally
        {
            await Admin.ExecAsync(_kit.Db, "GRANT SELECT ON audit.audit_events TO docrelay_app");
        }

        // The consumer's failure path: sentinel-valued payload fields (as a faulty or hostile producer could store them).
        var at = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        string Payload(string action = "workspace.updated", string resourceType = "workspace", string extra = "", Guid? workspace = null) =>
            $$"""{"action":"{{action}}","workspaceId":"{{workspace ?? _kit.WorkspaceId}}","actorUserId":"{{_kit.Owner.UserId}}","resourceType":"{{resourceType}}","resourceId":"{{_kit.WorkspaceId}}","occurredAt":"{{at}}"{{extra}}}""";
        var refused = new List<Guid>();
        foreach (var payload in new[]
        {
            Payload(action: "sentinel.qavrix_action"),
            Payload(resourceType: "sentinel-qavrix-type"),
            Payload(extra: ""","outcome":"sentinel_qavrix_outcome" """),
            Payload(extra: ""","outcome":"success","reasonCode":"sentinel_qavrix_reason" """),
            Payload(extra: ""","displayName":"Sentinel Extra Qavrix","email":"extra.qavrix@example.test" """, workspace: Guid.CreateVersion7()),
            """{"action":{"sentinel":"Qavrix nested"},"workspaceId":"Sentinel Qavrix"}""",
        })
        {
            refused.Add(await _kit.OutboxAsync(_kit.WorkspaceId, payload));
        }

        await SettleAsync(worker);
        foreach (var id in refused)
        {
            Assert.Equal(["dead"], await _kit.DeliveryStatusAsync(id));
        }

        Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM audit.audit_events WHERE source_event_id = ANY ($1)", refused.ToArray()));
        Assert.Equal(before + 1, await _kit.AuditCountAsync()); // only the outsider's own workspace creation was recorded meanwhile
        bodies.Add(("refused delivery jobs", await TextAsync(
            "SELECT row_to_json(j)::text FROM messaging.jobs j WHERE job_type = 'event.deliver' AND resource_id = ANY ($1)", [.. refused])));
        Assert.All(bodies, static b => Assert.NotEmpty(b.Text));
        AssertNoSentinel(bodies.Concat(LogTexts()));
        AssertLiveCapture(worker: true);
        // The 5xx came from the activity query itself, after the revoke: EF's failed-command event (20102) and its query failure
        // carrying the database refusal on the audit table.
        var afterFault = _apiLogs.Events.Skip(beforeFault).ToList();
        Assert.Contains(afterFault, static e => e.Level == LogLevel.Error && e.Category == "Microsoft.EntityFrameworkCore.Database.Command" && e.EventId == 20102);
        Assert.Contains(afterFault, static e => e.Level == LogLevel.Error && e.Category == "Microsoft.EntityFrameworkCore.Query"
            && e.Exception is Npgsql.PostgresException { SqlState: "42501" } error && error.MessageText.Contains("audit_events", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------------------------------------ producers

    /// <summary>A date field with a sentinel help text, and a single-choice field with sentinel option values and labels.</summary>
    private static string[] Fields(string suffix) =>
    [
        "{\"fieldKey\":" + JsonSerializer.Serialize(FieldKey + suffix) + ",\"label\":" + JsonSerializer.Serialize(FieldLabel + suffix)
            + ",\"helpText\":" + JsonSerializer.Serialize(HelpText + suffix) + ",\"isRequired\":true,\"position\":0,\"type\":\"date\",\"config\":{\"schemaVersion\":1}}",
        "{\"fieldKey\":" + JsonSerializer.Serialize(FieldKey + "_choice" + suffix) + ",\"label\":" + JsonSerializer.Serialize(FieldLabel + " choice" + suffix)
            + ",\"isRequired\":false,\"position\":1,\"type\":\"single_choice\",\"config\":{\"schemaVersion\":1,\"options\":["
            + "{\"value\":\"sentinel_qavrix_a\",\"label\":\"Sentinel option Qavrix A\"},{\"value\":\"sentinel_qavrix_b\",\"label\":\"Sentinel option Qavrix B\"}]}}",
    ];

    /// <summary>
    /// Producer failures with sentinel inputs: a validation 400, a duplicate 409, and a 5xx in the producer's own transaction
    /// (test-only revoke of the outbox insert, restored), after which nothing of that request is recorded. Returns the bodies.
    /// </summary>
    private async Task<List<(string Where, string Text)>> ProducerFailuresAsync(SessionBrowser browser)
    {
        var path = $"/workspaces/{_kit.WorkspaceId:D}/contacts";
        var bodies = new List<(string Where, string Text)>();
        foreach (var (name, body, status) in new (string, Dictionary<string, object?>, HttpStatusCode)[]
        {
            ("contact 400", ContactTestKit.Body(email: ContactName, displayName: ContactName, externalRef: ContactRef), HttpStatusCode.BadRequest),
            ("contact 409", ContactTestKit.Body(email: ContactEmail.ToUpperInvariant(), displayName: ContactName + " Dup"), HttpStatusCode.Conflict),
        })
        {
            using var response = await browser.SendAsync(HttpMethod.Post, path, body, headers: Key(name.Replace(' ', '-')));
            Assert.Equal(status, response.StatusCode);
            bodies.Add((name, await response.Content.ReadAsStringAsync(Ct)));
        }

        var before = _apiLogs.Events.Count;
        await Admin.ExecAsync(_kit.Db, "REVOKE INSERT ON messaging.outbox_messages FROM docrelay_app");
        try
        {
            using var fault = await browser.SendAsync(HttpMethod.Post, path,
                ContactTestKit.Body(email: "fault." + ContactEmail, displayName: ContactName + " Fault", externalRef: ContactRef + "-F"), headers: Key("c01-fault"));
            Assert.Equal(HttpStatusCode.InternalServerError, fault.StatusCode);
            bodies.Add(("contact 5xx", await fault.Content.ReadAsStringAsync(Ct)));
        }
        finally
        {
            await Admin.ExecAsync(_kit.Db, "GRANT INSERT ON messaging.outbox_messages TO docrelay_app");
        }

        Assert.Contains(_apiLogs.Events.Skip(before), static e => e.Level == LogLevel.Error && e.Exception is not null); // the fault was logged
        return bodies;
    }

    private async Task ContactsAsync(SessionBrowser browser)
    {
        var path = $"/workspaces/{_kit.WorkspaceId:D}/contacts";
        Guid id;
        string tag;
        using (var created = await browser.SendAsync(HttpMethod.Post, path,
            ContactTestKit.Body(email: ContactEmail, displayName: ContactName, externalRef: ContactRef), headers: Key("c01-create")))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            id = (await WorkspaceTestKit.JsonAsync(created)).GetProperty("id").GetGuid();
            tag = ContactTestKit.ETag(created);
        }

        using (var updated = await browser.SendAsync(HttpMethod.Patch, $"{path}/{id:D}",
            new Dictionary<string, object?> { ["displayName"] = ContactName + " II", ["externalRef"] = ContactRef + "-2" }, headers: IfMatch(tag)))
        {
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            tag = ContactTestKit.ETag(updated);
        }

        using (var archived = await browser.SendAsync(HttpMethod.Post, $"{path}/{id:D}/archive", null, headers: IfMatch(tag, "c01-archive")))
        {
            Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
            tag = ContactTestKit.ETag(archived);
        }

        using var restored = await browser.SendAsync(HttpMethod.Post, $"{path}/{id:D}/restore", null, headers: IfMatch(tag, "c01-restore"));
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
    }

    private async Task TemplatesAsync(SessionBrowser browser)
    {
        var path = $"/workspaces/{_kit.WorkspaceId:D}/templates";
        Guid id;
        using (var created = await browser.SendAsync(HttpMethod.Post, path,
            new RawJson(TemplateTestKit.CreateBody(TemplateName, TemplateDescription, Fields(""))), headers: Key("t02-create")))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            id = (await WorkspaceTestKit.JsonAsync(created)).GetProperty("id").GetGuid();
        }

        var template = $"{path}/{id:D}";
        async Task<string> TagAsync(string route)
        {
            using var read = await browser.SendAsync(HttpMethod.Get, route, null);
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            return TemplateTestKit.ETag(read);
        }

        using (var metadata = await browser.SendAsync(HttpMethod.Patch, template,
            new RawJson(JsonSerializer.Serialize(new { name = TemplateName + " II", description = TemplateDescription + " II" })), headers: IfMatch(await TagAsync(template))))
        {
            Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
        }

        using (var replaced = await browser.SendAsync(HttpMethod.Put, $"{template}/draft",
            new RawJson(TemplateTestKit.FieldsBody(Fields("_2"))), headers: IfMatch(await TagAsync($"{template}/draft"))))
        {
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        }

        var publish = IfMatch(await TagAsync($"{template}/draft"), "t03-publish");
        publish["X-Template-If-Match"] = await TagAsync(template);
        using (var published = await browser.SendAsync(HttpMethod.Post, $"{template}/draft/publish", null, headers: publish))
        {
            Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        }

        using (var draft = await browser.SendAsync(HttpMethod.Post, $"{template}/draft", null, headers: IfMatch(await TagAsync(template), "t02-draft")))
        {
            Assert.True(draft.IsSuccessStatusCode, draft.StatusCode.ToString());
        }

        using (var duplicated = await browser.SendAsync(HttpMethod.Post, $"{template}/duplicate", null, headers: Key("t03-duplicate")))
        {
            Assert.True(duplicated.IsSuccessStatusCode, duplicated.StatusCode.ToString());
        }

        using var archived = await browser.SendAsync(HttpMethod.Post, $"{template}/archive", null, headers: IfMatch(await TagAsync(template), "t03-archive"));
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
    }

    private static Dictionary<string, string> Key(string name) => new() { ["Idempotency-Key"] = KeyPrefix + name };

    private static Dictionary<string, string> IfMatch(string tag, string? key = null)
    {
        var headers = new Dictionary<string, string> { ["If-Match"] = tag };
        if (key is not null)
        {
            headers["Idempotency-Key"] = KeyPrefix + key;
        }

        return headers;
    }

    // ------------------------------------------------------------------------------------------------ the Worker and the scans

    /// <summary>A real Worker logging at Trace into the captures only; one attempt, so a refusal dead-letters at once.</summary>
    private IHost CaptureWorker() => _kit.CustomWorker(services =>
    {
        services.RemoveAll<ILoggerProvider>(); // the captures are the only sinks (no Trace output on the console)
        services.AddSingleton<ILoggerProvider>(_workerLogs);
        services.AddSingleton<ILoggerProvider>(_scopes);
    }, maxAttempts: 1, "--Logging:LogLevel:Default", "Trace", "--Logging:LogLevel:Microsoft.AspNetCore", "Warning");

    private Task DrainAsync(IHost worker) => _kit.DrainAsync(worker: worker);

    /// <summary>Catch-up passes and drains on <paramref name="worker"/> until a pass creates nothing.</summary>
    private async Task SettleAsync(IHost worker)
    {
        for (var round = 0; round < 10; round++)
        {
            var report = await _kit.PassAsync(worker: worker);
            await _kit.DrainAsync(worker: worker);
            if (report.DeliveriesCreated == 0)
            {
                return;
            }
        }

        Assert.Fail("The catch-up did not settle.");
    }

    /// <summary>Every list page of <paramref name="workspace"/> (5 per page) as the owner, each body as text.</summary>
    private async Task<(List<(string Where, string Text)> Pages, int Items)> PagesAsync(SessionBrowser browser, Guid workspace)
    {
        var pages = new List<(string, string)>();
        var items = 0;
        string? cursor = null;
        do
        {
            using var page = await _kit.ListAsync(browser, cursor is null ? "?limit=5" : $"?limit=5&cursor={Uri.EscapeDataString(cursor)}", workspace);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var text = await page.Content.ReadAsStringAsync(Ct);
            pages.Add(($"list {workspace}", text));
            using var document = JsonDocument.Parse(text);
            items += document.RootElement.GetProperty("items").GetArrayLength();
            var next = document.RootElement.GetProperty("nextCursor");
            cursor = next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);

        return (pages, items);
    }

    private async Task<string> TextAsync(string sql, params Guid[] ids) =>
        string.Join('\n', ids.Length == 0 ? await Admin.ColumnAsync<string>(_kit.Db, sql) : await Admin.ColumnAsync<string>(_kit.Db, sql, ids));

    private IEnumerable<(string Where, string Text)> LogTexts() =>
        _apiLogs.Events.Select(static e => ("api", e)).Concat(_workerLogs.Events.Select(static e => ("worker", e)))
            .SelectMany(static p => new[] { p.e.Message, p.e.Exception?.ToString() ?? "" }.Concat(p.e.Fields.Values)
                .Select(t => (Where: $"{p.Item1} log {p.e.Category} ({p.e.EventId})", Text: t)))
            .Concat(_scopes.States.Select(static s => (Where: "log scope", Text: s)));

    private static void AssertNoSentinel(IEnumerable<(string Where, string Text)> texts)
    {
        var leaks = texts.Where(static t => t.Text.Contains(Marker, StringComparison.OrdinalIgnoreCase)).Select(static t => t.Where).Distinct().ToList();
        Assert.True(leaks.Count == 0, "Sentinel found in: " + string.Join("; ", leaks));
    }

    /// <summary>The captures were live: Debug or Trace events and EF Core command events from the API, and from the Worker.</summary>
    private void AssertLiveCapture(bool worker)
    {
        Assert.Contains(_apiLogs.Events, static e => e.Level is LogLevel.Trace or LogLevel.Debug);
        Assert.Contains(_apiLogs.Events, static e => e.Category.StartsWith("Microsoft.EntityFrameworkCore.Database.Command", StringComparison.Ordinal));
        Assert.Contains(_apiLogs.Events, static e => e.Category.StartsWith("DocRelay.", StringComparison.Ordinal));
        if (worker)
        {
            Assert.Contains(_workerLogs.Events, static e => e.Level is LogLevel.Trace or LogLevel.Debug);
            Assert.Contains(_workerLogs.Events, static e => e.Category.StartsWith("Microsoft.EntityFrameworkCore.Database.Command", StringComparison.Ordinal));
        }

        Assert.NotEmpty(_scopes.States);
    }

    /// <summary>Records every logging scope's state as text (EventCapture ignores scopes).</summary>
    private sealed class ScopeCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> States { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(States);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<string> states) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                states.Enqueue(state is IEnumerable<KeyValuePair<string, object?>> pairs
                    ? string.Join(";", pairs.Select(static p => $"{p.Key}={p.Value}"))
                    : state.ToString() ?? "");
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => false;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
            }
        }
    }
}
