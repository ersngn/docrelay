using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static DocRelay.IntegrationTests.Workspaces.WorkspaceTestKit;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// W01 log redaction and the D-16 RequestPath disposition (owner decision D-16; I01-T03 L1 pattern). The production pipeline
/// logs at Trace (Microsoft.AspNetCore at its shipped Warning) across the success, replay, conflict, validation, bad-cursor,
/// not-found and server-fault paths. No workspace name, idempotency key, cursor, session cookie or CSRF token may appear in any
/// message, structured field, exception or scope, and the only W01 request paths in scopes are the two approved patterns
/// (<c>/api/v1/workspaces</c> and <c>/api/v1/workspaces/{workspaceId}</c>; cursors stay in the query, which is not recorded).
/// </summary>
public sealed partial class WorkspaceRedactionTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Name = "Sentinel Workspace 7c1e";
    private const string OtherName = "Sentinel Other 4a9d";
    private const string Operation = "w01-sentinel-op-5b2f8e0c";
    private const string Cursor = "SentinelCursor3e8a";
    private const string Zone = "Sentinel/Zone9d2a";
    private const string FaultName = "Sentinel Fault 1d6b";

    private readonly ScopeCapture _scopes = new();
    private WorkspaceTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _kit = await WorkspaceTestKit.CreateAsync(fixture, nameof(WorkspaceRedactionTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    [Fact]
    public async Task D16_no_workspace_input_or_secret_reaches_any_log_event_exception_or_scope()
    {
        var host = await _kit.StartAsync(new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Trace",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
        }, afterComposition: services => services.AddSingleton<ILoggerProvider>(_scopes));
        var owner = await _kit.SignedInUserAsync(host);
        var browser = owner.Browser;

        Guid id;
        using (var created = await CreateAsync(browser, Operation, Body(Name)))
        {
            id = await CreatedIdAsync(created);
        }

        using (var replay = await CreateAsync(browser, Operation, Body(Name)))
        {
            Assert.Equal(id, await CreatedIdAsync(replay));
        }

        using (var conflict = await CreateAsync(browser, Operation, Body(OtherName)))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        }

        using (var invalid = await CreateAsync(browser, NewKey(), Body(OtherName, timeZone: Zone)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }

        using (var list = await browser.SendAsync(HttpMethod.Get, "/workspaces", null))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        }

        using (var badCursor = await browser.SendAsync(HttpMethod.Get, $"/workspaces?cursor={Cursor}", null))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badCursor.StatusCode);
        }

        using (var read = await browser.SendAsync(HttpMethod.Get, $"/workspaces/{id}", null))
        {
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }

        using (var unknown = await browser.SendAsync(HttpMethod.Get, $"/workspaces/{Guid.CreateVersion7()}", null))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }

        // A server fault inside phase B (test-only, administrator-owned trigger): the exception path is logged at Error.
        await Admin.ExecAsync(_kit.Db, """
            CREATE FUNCTION workspace.test_fault() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'synthetic fault'; END $$;
            CREATE TRIGGER test_fault BEFORE INSERT ON workspace.settings FOR EACH ROW EXECUTE FUNCTION workspace.test_fault();
            """);
        using (var fault = await CreateAsync(browser, NewKey(), Body(FaultName)))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, fault.StatusCode);
        }

        var secrets = new[] { Name, OtherName, Operation, Cursor, Zone, FaultName, browser.SessionCookie!, browser.CsrfToken! };
        var texts = _kit.Session.Logs.Events
            .SelectMany(static e => new[] { e.Message, e.Exception?.ToString() ?? "" }.Concat(e.Fields.Values).Select(t => (Where: $"{e.Category} ({e.EventId})", Text: t)))
            .Concat(_scopes.States.Select(static s => (Where: "scope", Text: s)))
            .ToList();
        var leaks = secrets.Select((secret, index) => (index, places: texts.Where(t => t.Text.Contains(secret, StringComparison.OrdinalIgnoreCase)).Select(static t => t.Where).Distinct().ToList()))
            .Where(static l => l.places.Count > 0)
            .Select(static l => $"sentinel #{l.index} in {string.Join(", ", l.places)}")
            .ToList();
        Assert.True(leaks.Count == 0, string.Join("; ", leaks));

        // D-16: the W01 request paths recorded by hosting are exactly the approved patterns (no query string, no other shape).
        var paths = _scopes.States.SelectMany(static s => RequestPath().Matches(s).Select(static m => m.Groups[1].Value))
            .Where(static p => p.StartsWith("/api/v1/workspaces", StringComparison.Ordinal))
            .Distinct()
            .ToList();
        Assert.Contains("/api/v1/workspaces", paths);
        Assert.Contains($"/api/v1/workspaces/{id}", paths);
        Assert.All(paths, static p => Assert.Matches(ApprovedPath(), p));

        // The capture was live: the fault reached the exception handler and the W01 events were recorded.
        Assert.Contains(_kit.Session.Logs.Events, static e => e.Level == LogLevel.Error && e.Exception is not null);
        Assert.Contains(_kit.Session.Logs.Events, static e => e.Category.StartsWith("DocRelay.", StringComparison.Ordinal));
        Assert.Contains(_kit.Session.Logs.Events, static e => e.Level is LogLevel.Trace or LogLevel.Debug);
        Assert.Contains(_kit.Session.Logs.Events, static e => e.Category.StartsWith("Microsoft.EntityFrameworkCore.Database.Command", StringComparison.Ordinal));
    }

    [GeneratedRegex("RequestPath=([^;]*)")]
    private static partial Regex RequestPath();

    [GeneratedRegex("^/api/v1/workspaces(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})?$")]
    private static partial Regex ApprovedPath();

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
