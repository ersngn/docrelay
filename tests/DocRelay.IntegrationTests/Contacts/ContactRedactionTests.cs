using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static DocRelay.IntegrationTests.Contacts.ContactTestKit;

namespace DocRelay.IntegrationTests.Contacts;

/// <summary>
/// PII-01 on the normal flows (design §5.8; code review M-2): the production pipeline at Trace (Microsoft.AspNetCore at its
/// shipped Warning) across create, replay, conflict, duplicate, update, stale update, archive, restore, list, search, paging,
/// a bad cursor, validation and a server fault. No contact name, email, external reference, search term, idempotency key,
/// cursor, session cookie or CSRF token may appear in any message, structured field, exception or scope, and the only
/// Contacts request paths in scopes are the six templates with ids (no query string).
/// </summary>
public sealed partial class ContactRedactionTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Name = "Sentinelname Qorvath";
    private const string Email = "sentinel.qorvath@example.test";
    private const string Reference = "SENTINEL-REF-7731";
    private const string Term = "qorvath";
    private const string Retry = "c01-sentinel-retry-aaaaaaaa";

    private readonly ScopeCapture _scopes = new();
    private ContactTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _kit = await ContactTestKit.CreateAsync(fixture, nameof(ContactRedactionTests),
        new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = "Trace", ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning" },
        services => services.AddSingleton<ILoggerProvider>(_scopes));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    [Fact]
    public async Task PII_01_no_contact_input_or_secret_reaches_any_log_event_exception_or_scope()
    {
        var browser = _kit.Owner.Browser;
        Guid id;
        string etag;
        using (var created = await _kit.CreateAsync(browser, Body(email: Email, displayName: Name, externalRef: Reference), Retry))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            id = (await JsonAsync(created)).GetProperty("id").GetGuid();
            etag = ETag(created);
        }

        using (var replay = await _kit.CreateAsync(browser, Body(email: Email, displayName: Name, externalRef: Reference), Retry))
        using (var conflict = await _kit.CreateAsync(browser, Body(email: "other." + Email, displayName: Name), Retry))
        using (var duplicate = await _kit.CreateAsync(browser, Body(email: Email.ToUpperInvariant(), displayName: Name)))
        using (var invalid = await _kit.CreateAsync(browser, Body(email: Name, displayName: Name)))
        {
            Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
            Assert.Equal("IDEMPOTENCY_CONFLICT", await CodeAsync(conflict));
            Assert.Equal("DUPLICATE_CONTACT", await CodeAsync(duplicate));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }

        using (var updated = await _kit.PatchAsync(browser, id, new Dictionary<string, object?> { ["displayName"] = Name + " II" }, etag))
        using (var stale = await _kit.PatchAsync(browser, id, new Dictionary<string, object?> { ["externalRef"] = Reference + "X" }, etag))
        {
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            Assert.Equal((HttpStatusCode)412, stale.StatusCode);
            etag = ETag(updated);
        }

        await _kit.ContactAsync(email: "second." + Email, displayName: Name + " Second");
        string cursor;
        using (var page = await _kit.ListAsync(browser, $"?limit=1&search={Term}"))
        {
            cursor = (await JsonAsync(page)).GetProperty("nextCursor").GetString()!;
        }

        using (var next = await _kit.ListAsync(browser, $"?limit=1&search={Term}&cursor={Uri.EscapeDataString(cursor)}"))
        using (var bad = await _kit.ListAsync(browser, $"?limit=1&search={Term}x&cursor={Uri.EscapeDataString(cursor)}"))
        using (var archived = await _kit.ArchiveAsync(browser, id, etag))
        {
            Assert.Equal(HttpStatusCode.OK, next.StatusCode);
            Assert.Equal("INVALID_CURSOR", await CodeAsync(bad));
            Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
            using var restored = await _kit.RestoreAsync(browser, id, ETag(archived));
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        }

        // A server fault on the write path (the exception handler logs it at Error).
        await Admin.ExecAsync(_kit.Db, """
            CREATE FUNCTION contacts.test_fault() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'synthetic fault'; END $$;
            CREATE TRIGGER test_fault BEFORE INSERT ON contacts.contacts FOR EACH ROW EXECUTE FUNCTION contacts.test_fault();
            """);
        using (var fault = await _kit.CreateAsync(browser, Body(email: "fault." + Email, displayName: Name + " Fault", externalRef: Reference)))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, fault.StatusCode);
        }

        await Admin.ExecAsync(_kit.Db, "DROP TRIGGER test_fault ON contacts.contacts; DROP FUNCTION contacts.test_fault()");

        var secrets = new[] { "Sentinelname", "qorvath", Reference, Retry, cursor, browser.SessionCookie!, browser.CsrfToken! };
        var texts = _kit.Workspaces.Session.Logs.Events
            .SelectMany(static e => new[] { e.Message, e.Exception?.ToString() ?? "" }.Concat(e.Fields.Values).Select(t => (Where: $"{e.Category} ({e.EventId})", Text: t)))
            .Concat(_scopes.States.Select(static s => (Where: "scope", Text: s)))
            .ToList();
        var leaks = secrets.Select((secret, index) => (index, places: texts.Where(t => t.Text.Contains(secret, StringComparison.OrdinalIgnoreCase)).Select(static t => t.Where).Distinct().ToList()))
            .Where(static l => l.places.Count > 0)
            .Select(static l => $"sentinel #{l.index} in {string.Join(", ", l.places)}")
            .ToList();
        Assert.True(leaks.Count == 0, string.Join("; ", leaks));

        var paths = _scopes.States.SelectMany(static s => RequestPath().Matches(s).Select(static m => m.Groups[1].Value))
            .Where(static p => p.Contains("/contacts", StringComparison.Ordinal))
            .Distinct()
            .ToList();
        Assert.NotEmpty(paths);
        Assert.All(paths, static p => Assert.Matches(ApprovedPath(), p));

        // The capture was live: the fault reached the exception handler and EF commands were traced.
        Assert.Contains(_kit.Workspaces.Session.Logs.Events, static e => e.Level == LogLevel.Error && e.Exception is not null);
        Assert.Contains(_kit.Workspaces.Session.Logs.Events, static e => e.Category.StartsWith("Microsoft.EntityFrameworkCore.Database.Command", StringComparison.Ordinal));
    }

    [GeneratedRegex("RequestPath=([^;]*)")]
    private static partial Regex RequestPath();

    [GeneratedRegex("^/api/v1/workspaces/[0-9a-f-]{36}/contacts(/[0-9a-f-]{36}(/archive|/restore)?)?$")]
    private static partial Regex ApprovedPath();

    /// <summary>Records every logging scope's state as text (the event capture ignores scopes).</summary>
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
