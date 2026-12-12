using System.Net;
using System.Text;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.IntegrationTests.Contacts;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using static DocRelay.IntegrationTests.Api.Csrf.FormBodyCsrfKit;

namespace DocRelay.IntegrationTests.Api.Csrf;

/// <summary>
/// SEC-CSRF-01 with real business sessions on PostgreSQL (design §13: T5, T7, T8, T9 (c), T10, T17): a signed-in browser
/// without the header cannot make the application read a form; header-token flows are unchanged; the key-ring outcome is
/// characterized. Synthetic accounts only (<c>@example.test</c>).
/// </summary>
public sealed class FormBodyCsrfSessionTests(PostgresFixture fixture) : IAsyncLifetime
{
    private ContactTestKit _kit = null!;

    public async ValueTask InitializeAsync()
    {
        _kit = await ContactTestKit.CreateAsync(fixture, nameof(FormBodyCsrfSessionTests), afterComposition: Compose);
        AssertConfiguration(_kit.Host.Services);
    }

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private static Dictionary<string, string> SessionCookies(SessionBrowser browser) =>
        browser.Cookies.Where(static c => c.Key != CsrfOptions.CookieName).ToDictionary(static c => c.Key, static c => c.Value);

    private static string CsrfCookie(SessionBrowser browser) => browser.Cookies[CsrfOptions.CookieName];

    private string Contacts => $"/api/v1/workspaces/{_kit.WorkspaceId:D}/contacts";

    // ---------- T5: a real session without the header ----------

    [Fact]
    public async Task T5_a_signed_in_browser_without_the_header_cannot_make_the_application_read_a_form()
    {
        var owner = _kit.Owner.Browser;
        Assert.NotNull(owner.SessionCookie);
        var (contact, etag) = await _kit.ContactAsync();
        // Every enumerated unsafe production endpoint (acceptance criterion 1, session-only), plus the owner's real workspace
        // and contact, so the routes that do exist for this session are covered too.
        var targets = UnsafeProductionTargets(_kit.Host.Services).Select(static t => (t.Method, t.Path))
            .Concat([("POST", Contacts), ("PATCH", $"{Contacts}/{contact:D}"), ("POST", $"{Contacts}/{contact:D}/archive"),
                ("POST", $"{Contacts}/{contact:D}/restore")])
            .ToList();
        Assert.True(targets.Count >= 14, $"only {targets.Count} session targets");
        foreach (var (method, path) in targets)
        {
            foreach (var body in new[] { CountingBody.UrlEncoded(), CountingBody.MultipartFile(), CountingBody.UrlEncoded(chunked: true) })
            {
                var outcome = await SendAsync(_kit.Host, new Probe
                {
                    Method = method, Path = path, Content = body, Cookies = [CsrfCookie(owner)], OtherCookies = SessionCookies(owner),
                    Headers = new Dictionary<string, string> { ["If-Match"] = etag, ["Idempotency-Key"] = ContactTestKit.NewKey() },
                });
                await AssertRejectedUnreadAsync(outcome, body, $"session, no header → {method} {path}");
            }
        }

        // nothing changed: the session still works and the contact is untouched
        using var get = await _kit.GetAsync(owner, contact);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal(etag, ContactTestKit.ETag(get));
    }

    // ---------- T7: the session-bound token in the form field is not accepted ----------

    [Fact]
    public async Task T7_a_valid_session_token_in_the_form_field_without_the_header_is_rejected()
    {
        var owner = _kit.Owner.Browser;
        var form = new StringContent($"__dr_csrf={Uri.EscapeDataString(owner.CsrfToken!)}&type=person&displayName=T7&email=t7%40example.test&locale=en",
            Encoding.ASCII, "application/x-www-form-urlencoded");
        var outcome = await SendAsync(_kit.Host, new Probe
        {
            Method = "POST", Path = Contacts, Content = form, Cookies = [CsrfCookie(owner)], OtherCookies = SessionCookies(owner),
            Headers = new Dictionary<string, string> { ["Idempotency-Key"] = ContactTestKit.NewKey() },
        });
        await AssertRejectedUnreadAsync(outcome, null, "session, form-field token only");
        Assert.Equal(0, (await _kit.EffectsAsync()).Contacts);
    }

    // ---------- T8: header-token JSON flows keep their outcomes; without the header each is 403 ----------

    [Fact]
    public async Task T8_header_token_flows_are_unchanged_and_need_the_header()
    {
        var host = _kit.Host;
        var session = _kit.Workspaces.Session;
        var email = SessionTestKit.NewEmail();

        // register (public bootstrap)
        var anonymous = await SessionBrowser.OpenAsync(host, NextPeer());
        using (var noHeader = await anonymous.SendAsync(HttpMethod.Post, "/auth/register", new { email, locale = "en" }, withCsrf: false))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);
        }

        using (var registered = await anonymous.SendAsync(HttpMethod.Post, "/auth/register", new { email, locale = "en" }))
        {
            Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        }

        // resend (public bootstrap)
        using (var noHeader = await anonymous.SendAsync(HttpMethod.Post, "/auth/email/resend", new { email, locale = "en" }, withCsrf: false))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);
        }

        using (var resent = await anonymous.SendAsync(HttpMethod.Post, "/auth/email/resend", new { email, locale = "en" }))
        {
            Assert.Equal(HttpStatusCode.OK, resent.StatusCode);
        }

        // verify (public bootstrap)
        string token;
        await using (var harness = IdentityHarness.Create(session.Db, keyDirectory: session.OutboundKeys))
        {
            token = (await harness.QueuedTokensAsync(email)).Last();
        }

        var verify = new Dictionary<string, object?>
        {
            ["token"] = token, ["displayName"] = "Synthetic Owner", ["password"] = SessionTestKit.Passphrase, ["acceptTerms"] = true,
            ["termsVersion"] = IdentityHarness.TermsVersion, ["locale"] = "en",
        };
        using (var noHeader = await anonymous.SendAsync(HttpMethod.Post, "/auth/email/verify", verify, withCsrf: false))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);
        }

        using (var verified = await anonymous.SendAsync(HttpMethod.Post, "/auth/email/verify", verify))
        {
            Assert.Equal(HttpStatusCode.NoContent, verified.StatusCode);
        }

        // sign-in (public bootstrap)
        var browser = await SessionBrowser.OpenAsync(host, NextPeer());
        using (var noHeader = await browser.SendAsync(HttpMethod.Post, "/auth/session", SessionBrowser.Login(email, SessionTestKit.Passphrase), withCsrf: false))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);
        }

        using (var signedIn = await browser.SignInAsync(email))
        {
            Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        }

        await browser.RefreshCsrfAsync();

        // workspace create
        var workspaceKey = WorkspaceTestKit.NewKey();
        using (var noHeader = await browser.SendAsync(HttpMethod.Post, "/workspaces", WorkspaceTestKit.Body(),
                   withCsrf: false, headers: new Dictionary<string, string> { ["Idempotency-Key"] = workspaceKey }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);
        }

        Guid workspace;
        using (var created = await WorkspaceTestKit.CreateAsync(browser, workspaceKey))
        {
            workspace = await WorkspaceTestKit.CreatedIdAsync(created);
        }

        // contacts create, update, archive, restore
        var path = $"/workspaces/{workspace:D}/contacts";
        using (var noHeader = await browser.SendAsync(HttpMethod.Post, path, ContactTestKit.Body(), withCsrf: false,
                   headers: new Dictionary<string, string> { ["Idempotency-Key"] = ContactTestKit.NewKey() }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);
        }

        Guid contact;
        string etag;
        using (var created = await _kit.CreateAsync(browser, ContactTestKit.Body(), workspaceId: workspace))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            contact = (await ContactTestKit.JsonAsync(created)).GetProperty("id").GetGuid();
            etag = ContactTestKit.ETag(created);
        }

        var patch = new Dictionary<string, object?> { ["displayName"] = "Synthetic Renamed" };
        using (var noHeader = await browser.SendAsync(HttpMethod.Patch, $"{path}/{contact:D}", patch, withCsrf: false,
                   headers: new Dictionary<string, string> { ["If-Match"] = etag }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);
        }

        using (var updated = await _kit.PatchAsync(browser, contact, patch, etag, workspace))
        {
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            etag = ContactTestKit.ETag(updated);
        }

        using (var noHeader = await browser.SendAsync(HttpMethod.Post, $"{path}/{contact:D}/archive", null, withCsrf: false,
                   headers: new Dictionary<string, string> { ["If-Match"] = etag, ["Idempotency-Key"] = ContactTestKit.NewKey() }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);
        }

        using (var archived = await _kit.ArchiveAsync(browser, contact, etag, workspaceId: workspace))
        {
            Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
            etag = ContactTestKit.ETag(archived);
        }

        using (var noHeader = await browser.SendAsync(HttpMethod.Post, $"{path}/{contact:D}/restore", null, withCsrf: false,
                   headers: new Dictionary<string, string> { ["If-Match"] = etag, ["Idempotency-Key"] = ContactTestKit.NewKey() }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);
        }

        using (var restored = await _kit.RestoreAsync(browser, contact, etag, workspaceId: workspace))
        {
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        }

        // sign-out
        using (var noHeader = await browser.SendAsync(HttpMethod.Delete, "/auth/session", null, withCsrf: false))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);
        }

        using (var signedOut = await browser.SendAsync(HttpMethod.Delete, "/auth/session", null))
        {
            Assert.Equal(HttpStatusCode.NoContent, signedOut.StatusCode);
        }
    }

    // ---------- T9 (c): a valid header with a form body reaches the endpoint's own reader ----------

    [Fact]
    public async Task T9c_a_valid_header_with_a_form_body_reaches_the_contacts_reader()
    {
        var owner = _kit.Owner.Browser;
        var form = new StringContent("type=person&displayName=T9&email=t9%40example.test&locale=en", Encoding.ASCII, "application/x-www-form-urlencoded");
        var outcome = await SendAsync(_kit.Host, new Probe
        {
            Method = "POST", Path = Contacts, Content = form, Cookies = [CsrfCookie(owner)], OtherCookies = SessionCookies(owner), Tokens = [owner.CsrfToken!],
            Headers = new Dictionary<string, string> { ["Idempotency-Key"] = ContactTestKit.NewKey() },
        });
        Assert.Equal(HttpStatusCode.BadRequest, outcome.Status);
        Assert.False(outcome.FormRead); // the Contacts reader reads JSON bytes itself; it never parses a form
        Assert.Equal(0, (await _kit.EffectsAsync()).Contacts);
    }

    // ---------- T10: tokens of another session or from before sign-in ----------

    [Fact]
    public async Task T10_other_session_and_pre_sign_in_tokens_with_a_form_are_rejected_unread()
    {
        var owner = _kit.Owner.Browser;
        var other = await _kit.Workspaces.SignedInUserAsync(_kit.Host);
        var anonymous = await SessionBrowser.OpenAsync(_kit.Host, NextPeer());
        foreach (var (name, token, cookie) in new[]
                 {
                     ("another session's token", other.Browser.CsrfToken!, CsrfCookie(other.Browser)),
                     ("a token from before sign-in", anonymous.CsrfToken!, CsrfCookie(anonymous)),
                 })
        {
            var body = CountingBody.UrlEncoded();
            var outcome = await SendAsync(_kit.Host, new Probe
            {
                Method = "POST", Path = Contacts, Content = body, Cookies = [cookie], OtherCookies = SessionCookies(owner), Tokens = [token],
                Headers = new Dictionary<string, string> { ["Idempotency-Key"] = ContactTestKit.NewKey() },
            });
            await AssertRejectedUnreadAsync(outcome, body, name);
        }
    }

    // ---------- T17: a replica that cannot use the key ring (characterization; any 500 stops the package) ----------

    [Fact]
    public async Task T17_a_replica_without_a_usable_key_answers_403_never_500()
    {
        var emptyKeys = Directory.CreateTempSubdirectory("docrelay-sec-csrf-01-nokeys-").FullName;
        try
        {
            await using var replica = await _kit.Workspaces.Session.StartAsync(new Dictionary<string, string?>
            {
                [$"{ApiDataProtectionOptions.SectionName}:KeyDirectory"] = emptyKeys,
                [$"{ApiDataProtectionOptions.SectionName}:GenerateKeys"] = "false",
            }, afterComposition: Compose);
            var anonymous = await SessionBrowser.OpenAsync(_kit.Host, NextPeer()); // a valid-looking token from the main ring
            var outcomes = new List<(string Name, Outcome Outcome)>();
            foreach (var (name, content) in new (string, HttpContent)[]
                     {
                         ("JSON sign-in", CountingBody.Json("{\"email\":\"t17@example.test\",\"password\":\"x\",\"rememberMe\":false}")),
                         ("form", CountingBody.UrlEncoded()),
                     })
            {
                outcomes.Add((name, await SendAsync(replica, new Probe
                {
                    Method = "POST", Path = "/api/v1/auth/session", Content = content, Cookies = [CsrfCookie(anonymous)], Tokens = [anonymous.CsrfToken!],
                })));
            }

            foreach (var (name, outcome) in outcomes)
            {
                TestContext.Current.SendDiagnosticMessage($"SEC-CSRF-01 T17 {name}: {(int)outcome.Status} {outcome.Code}");
                Assert.NotEqual(HttpStatusCode.InternalServerError, outcome.Status);
                Assert.Equal((HttpStatusCode.Forbidden, "CSRF_INVALID"), (outcome.Status, outcome.Code)); // pre-existing (design §7, §11)
                Assert.False(outcome.FormRead);
            }
        }
        finally
        {
            Directory.Delete(emptyKeys, recursive: true);
        }
    }
}
