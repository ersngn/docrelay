using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocRelay.Identity.Endpoints.Sessions;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// I02-T01/T03 through the real API pipeline, the production business scheme and the production API key ring on real
/// PostgreSQL with the real control role (design note I02 §8: T1–T3, T5–T6, T8–T17, T19, T23). Never the test
/// authentication handler.
/// </summary>
public sealed class BusinessSessionTests(PostgresFixture fixture) : IAsyncLifetime
{
    private SessionTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _kit = await SessionTestKit.CreateAsync(fixture, nameof(BusinessSessionTests));

    public async ValueTask DisposeAsync() => await _kit.DisposeAsync();

    private Task<long> SessionRowsAsync(string? where = null) =>
        Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM identity.sessions" + (where is null ? "" : " WHERE " + where));

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static string? SetCookie(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) ? values.SingleOrDefault(v => v.StartsWith(name + "=", StringComparison.Ordinal)) : null;

    private static Task<HttpResponseMessage> StateAsync(SessionBrowser browser) => browser.SendAsync(HttpMethod.Get, "/auth/session", null, withCsrf: false);

    [Fact]
    public async Task T1_sign_in_creates_one_durable_session_then_sets_a_secure_host_only_cookie()
    {
        await using var host = await _kit.StartAsync();
        var email = await _kit.ActivatedAccountAsync(host);
        var browser = await SessionBrowser.OpenAsync(host);

        using var response = await browser.SignInAsync(email);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("""{"state":"authenticated"}""", await response.Content.ReadAsStringAsync(Ct));
        var cookie = SetCookie(response, SessionBrowser.SessionCookieName)!;
        var attributes = cookie.Split(';').Skip(1).Select(static a => a.Trim().ToLowerInvariant()).ToList();
        Assert.Contains("httponly", attributes);
        Assert.Contains("secure", attributes);
        Assert.Contains("samesite=lax", attributes);
        Assert.Contains("path=/", attributes);
        Assert.DoesNotContain(attributes, static a => a.StartsWith("domain", StringComparison.Ordinal));
        Assert.DoesNotContain(attributes, static a => a.StartsWith("expires", StringComparison.Ordinal)); // a browser-session cookie

        Assert.Equal(1L, await SessionRowsAsync("revoked_at IS NULL AND audience = 'business'"));
        // created_at is the insert's own clock reading, milliseconds after the reading that set expires_at.
        Assert.Equal(1L, await SessionRowsAsync("abs(extract(epoch FROM expires_at - created_at) - 28800) < 1 AND NOT persistent"));
        Assert.Equal(0L, await SessionRowsAsync($"position(convert_to('{browser.SessionCookie}', 'UTF8') in secret_hash) > 0")); // no handle stored

        using var state = await StateAsync(browser);
        Assert.Equal(HttpStatusCode.OK, state.StatusCode);
        var body = await JsonAsync(state);
        Assert.Equal(["userId", "expiresAt"], body.EnumerateObject().Select(static p => p.Name));
        Assert.Equal(await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT user_id FROM identity.sessions"), body.GetProperty("userId").GetGuid());
        Assert.Equal(0L, await Admin.RowsOutsideIdentityAsync(_kit.Db)); // no workspace, membership, billing or trial row
    }

    [Fact]
    public async Task Remember_me_only_makes_the_cookie_persistent_within_the_same_lifetimes()
    {
        await using var host = await _kit.StartAsync();
        var email = await _kit.ActivatedAccountAsync(host);
        var browser = await SessionBrowser.OpenAsync(host);

        using var response = await browser.SignInAsync(email, rememberMe: true);

        var cookie = SetCookie(response, SessionBrowser.SessionCookieName)!;
        var expires = DateTimeOffset.Parse(cookie.Split(';').Select(static a => a.Trim()).Single(a => a.StartsWith("expires=", StringComparison.OrdinalIgnoreCase))[8..],
            System.Globalization.CultureInfo.InvariantCulture);
        var stored = await Admin.ScalarAsync<DateTimeOffset>(_kit.Db, "SELECT expires_at FROM identity.sessions");
        Assert.InRange((expires - stored).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(1));
        Assert.Equal(1L, await SessionRowsAsync("persistent AND abs(extract(epoch FROM expires_at - created_at) - 28800) < 1"));
    }

    [Fact]
    public async Task T3_every_refusal_is_the_same_401_and_creates_no_session_or_cookie()
    {
        await using var host = await _kit.StartAsync();
        var confirmed = await _kit.ActivatedAccountAsync(host);
        var mfa = await _kit.ActivatedAccountAsync(host);
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.users SET two_factor_enabled = true WHERE normalized_email = upper($1)", mfa);
        var pending = SessionTestKit.NewEmail();
        await _kit.PendingAccountAsync(host, pending);

        var bodies = new List<string>();
        foreach (var (email, password) in new[]
                 {
                     (SessionTestKit.NewEmail(), SessionTestKit.Passphrase), // unknown
                     (confirmed, "a different passphrase"),               // wrong password
                     (pending, SessionTestKit.Passphrase),                  // pending: no password exists
                     (mfa, "a different passphrase"),                       // wrong password of an MFA account: no challenge
                 })
        {
            var browser = await SessionBrowser.OpenAsync(host);
            using var response = await browser.SignInAsync(email, password);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Null(SetCookie(response, SessionBrowser.SessionCookieName));
            var body = await JsonAsync(response);
            Assert.Equal("INVALID_CREDENTIALS", body.GetProperty("code").GetString());
            bodies.Add(string.Join(",", body.EnumerateObject().Where(static p => p.Name != "traceId").Select(static p => $"{p.Name}={p.Value}")));
        }

        Assert.Single(bodies.Distinct());
        Assert.Equal(0L, await SessionRowsAsync());
        Assert.Empty(_kit.Logs.Of(44003));

        // I04 (ADR-015 A11 supersedes A8.6): the correct password of an MFA account gets a challenge, never a session.
        var second = await SessionBrowser.OpenAsync(host);
        using (var challenged = await second.SignInAsync(mfa, SessionTestKit.Passphrase))
        {
            Assert.Equal(HttpStatusCode.OK, challenged.StatusCode);
            var body = await JsonAsync(challenged);
            Assert.Equal("mfa_required", body.GetProperty("state").GetString());
            Assert.True(Guid.TryParse(body.GetProperty("challengeId").GetString(), out _));
            Assert.Null(SetCookie(challenged, SessionBrowser.SessionCookieName));
            Assert.NotNull(SetCookie(challenged, "__Host-dr-mfa"));
        }

        Assert.Equal(0L, await SessionRowsAsync());
        Assert.Single(_kit.Logs.Of(44003)); // the challenge is the only distinguished sign-in event in the operations log

        var malformed = await SessionBrowser.OpenAsync(host);
        using var invalid = await malformed.SendAsync(HttpMethod.Post, "/auth/session", SessionBrowser.Login("not-an-address", "x"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task T8_sign_in_rotates_a_presented_session_and_never_accepts_a_client_chosen_one()
    {
        await using var host = await _kit.StartAsync();
        var alice = await _kit.ActivatedAccountAsync(host);
        var bob = await _kit.ActivatedAccountAsync(host);
        var browser = await SessionBrowser.OpenAsync(host);
        using (var first = await browser.SignInAsync(alice))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        var aliceCookie = browser.SessionCookie!;
        await browser.RefreshCsrfAsync(); // the token is bound to the session
        using (var second = await browser.SignInAsync(bob))
        {
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        }

        Assert.NotEqual(aliceCookie, browser.SessionCookie);
        Assert.Equal(1L, await SessionRowsAsync("revoked_at IS NOT NULL"));
        Assert.Equal(1L, await SessionRowsAsync("revoked_at IS NULL"));
        var replay = browser.On(host);
        replay.SetCookie(SessionBrowser.SessionCookieName, aliceCookie);
        using (var replayed = await StateAsync(replay))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, replayed.StatusCode);
        }

        // A value the client chose (or one sealed for another purpose) is never a session, and sign-in replaces it.
        var forged = await SessionBrowser.OpenAsync(host);
        var protector = host.Services.GetRequiredService<IDataProtectionProvider>();
        foreach (var value in new[] { "client-chosen", protector.CreateProtector("Microsoft.AspNetCore.Antiforgery.AntiforgeryToken.v1").Protect("x"),
                     protector.CreateProtector(BusinessSessionCookie.Purpose).Protect(Convert.ToBase64String(new byte[32])) })
        {
            forged.SetCookie(SessionBrowser.SessionCookieName, value);
            using var state = await StateAsync(forged);
            Assert.Equal(HttpStatusCode.Unauthorized, state.StatusCode);
        }

        await forged.RefreshCsrfAsync();
        using (var signIn = await forged.SignInAsync(alice))
        {
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
            Assert.NotEqual(protector.CreateProtector(BusinessSessionCookie.Purpose).Protect(Convert.ToBase64String(new byte[32])), forged.SessionCookie);
        }
    }

    [Fact]
    public async Task T9_sign_out_revokes_durably_deletes_the_cookie_and_the_old_cookie_never_works_again()
    {
        await using var host = await _kit.StartAsync();
        var email = await _kit.ActivatedAccountAsync(host);
        var browser = await SessionBrowser.OpenAsync(host);
        using (var signIn = await browser.SignInAsync(email))
        {
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        }

        var cookie = browser.SessionCookie!;
        await browser.RefreshCsrfAsync();
        using var signOut = await browser.SendAsync(HttpMethod.Delete, "/auth/session", null);

        Assert.Equal(HttpStatusCode.NoContent, signOut.StatusCode);
        var deletion = SetCookie(signOut, SessionBrowser.SessionCookieName)!.ToLowerInvariant();
        Assert.Contains("expires=thu, 01 jan 1970", deletion, StringComparison.Ordinal);
        Assert.Contains("secure", deletion, StringComparison.Ordinal);
        Assert.Contains("path=/", deletion, StringComparison.Ordinal);
        Assert.Contains("samesite=lax", deletion, StringComparison.Ordinal);
        Assert.Equal(1L, await SessionRowsAsync("revoked_at IS NOT NULL"));
        Assert.Null(browser.SessionCookie);

        var replay = browser.On(host);
        replay.SetCookie(SessionBrowser.SessionCookieName, cookie);
        using (var state = await StateAsync(replay))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, state.StatusCode);
        }

        // The token was bound to the revoked session: CSRF (before authorization) refuses it. With a fresh anonymous token
        // the contract answer for a missing session is 401 AUTH_REQUIRED, which the portal treats as signed out.
        using (var stale = await replay.SendAsync(HttpMethod.Delete, "/auth/session", null))
        {
            Assert.Equal(HttpStatusCode.Forbidden, stale.StatusCode);
        }

        await replay.RefreshCsrfAsync();
        using (var again = await replay.SendAsync(HttpMethod.Delete, "/auth/session", null))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, again.StatusCode);
        }
    }

    [Fact]
    public async Task T14_session_routes_are_not_anonymous()
    {
        await using var host = await _kit.StartAsync();
        var browser = await SessionBrowser.OpenAsync(host);

        using var state = await StateAsync(browser);
        using var signOut = await browser.SendAsync(HttpMethod.Delete, "/auth/session", null);

        Assert.Equal(HttpStatusCode.Unauthorized, state.StatusCode);
        Assert.Equal("AUTH_REQUIRED", (await JsonAsync(state)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, signOut.StatusCode);
    }

    [Fact]
    public async Task T15_csrf_and_origin_guard_sign_in_and_sign_out_and_tokens_are_bound_to_the_session()
    {
        await using var host = await _kit.StartAsync();
        var email = await _kit.ActivatedAccountAsync(host);
        var browser = await SessionBrowser.OpenAsync(host);
        var anonymousToken = browser.CsrfToken;

        using (var noToken = await browser.SendAsync(HttpMethod.Post, "/auth/session", SessionBrowser.Login(email, SessionTestKit.Passphrase), withCsrf: false))
        using (var foreign = await browser.SendAsync(HttpMethod.Post, "/auth/session", SessionBrowser.Login(email, SessionTestKit.Passphrase), origin: "https://evil.example"))
        using (var noOrigin = await browser.SendAsync(HttpMethod.Post, "/auth/session", SessionBrowser.Login(email, SessionTestKit.Passphrase), origin: null))
        {
            Assert.All([noToken, foreign, noOrigin], r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
        }

        Assert.Equal(0L, await SessionRowsAsync());
        using (var signIn = await browser.SignInAsync(email))
        {
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        }

        // The pre-sign-in token no longer validates for the signed-in session.
        using (var stale = await browser.SendAsync(HttpMethod.Delete, "/auth/session", null))
        {
            Assert.Equal(HttpStatusCode.Forbidden, stale.StatusCode);
            Assert.Equal("CSRF_INVALID", (await JsonAsync(stale)).GetProperty("code").GetString());
        }

        Assert.Equal(anonymousToken, browser.CsrfToken);
        await browser.RefreshCsrfAsync();
        var firstSessionToken = browser.CsrfToken;

        // A token from one session of the same user fails in the next session.
        var second = await SessionBrowser.OpenAsync(host, browser.Peer);
        using (var signIn = await second.SignInAsync(email))
        {
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        }

        second.CsrfToken = firstSessionToken;
        second.SetCookie("__Host-dr-csrf", browser.Cookies["__Host-dr-csrf"]);
        using (var crossSession = await second.SendAsync(HttpMethod.Delete, "/auth/session", null))
        {
            Assert.Equal(HttpStatusCode.Forbidden, crossSession.StatusCode);
        }

        using (var cross = await browser.SendAsync(HttpMethod.Delete, "/auth/session", null, origin: "https://evil.example"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, cross.StatusCode);
        }

        Assert.Equal(0L, await SessionRowsAsync("revoked_at IS NOT NULL"));
        using (var ok = await browser.SendAsync(HttpMethod.Delete, "/auth/session", null))
        {
            Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        }
    }

    [Fact]
    public async Task T11_idle_and_absolute_expiry_are_decided_by_the_database_clock()
    {
        await using var host = await _kit.StartAsync();
        var email = await _kit.ActivatedAccountAsync(host);
        var browser = await SessionBrowser.OpenAsync(host);
        using (await browser.SignInAsync(email))
        {
        }

        async Task<HttpStatusCode> StatusAsync()
        {
            using var response = await StateAsync(browser);
            return response.StatusCode;
        }

        // Idle: just inside 30 minutes is valid (and refreshes last_seen_at); just past it is not.
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET last_seen_at = now() - interval '29 minutes 50 seconds'");
        Assert.Equal(HttpStatusCode.OK, await StatusAsync());
        Assert.True(await Admin.ScalarAsync<bool>(_kit.Db, "SELECT last_seen_at > now() - interval '5 seconds' FROM identity.sessions"));
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET last_seen_at = now() - interval '30 minutes 1 second'");
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync());

        // Absolute: activity never extends it.
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET last_seen_at = now(), expires_at = now() + interval '3 seconds'");
        Assert.Equal(HttpStatusCode.OK, await StatusAsync());
        for (var attempt = 0; attempt < 100 && await Admin.ScalarAsync<bool>(_kit.Db, "SELECT expires_at > now() FROM identity.sessions"); attempt++)
        {
            await Task.Delay(100, Ct);
        }

        await Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET last_seen_at = expires_at");
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync());
    }

    [Fact]
    public async Task T12_a_security_stamp_change_invalidates_every_session_of_the_account()
    {
        await using var host = await _kit.StartAsync();
        var email = await _kit.ActivatedAccountAsync(host);
        var one = await SessionBrowser.OpenAsync(host);
        var two = await SessionBrowser.OpenAsync(host);
        using (await one.SignInAsync(email))
        using (await two.SignInAsync(email))
        {
        }

        await Admin.ExecAsync(_kit.Db, "UPDATE identity.users SET security_stamp = 'ROTATED' WHERE normalized_email = upper($1)", email);

        foreach (var browser in new[] { one, two })
        {
            using var state = await StateAsync(browser);
            Assert.Equal(HttpStatusCode.Unauthorized, state.StatusCode);
        }
    }

    [Fact]
    public async Task T13_a_business_session_is_never_accepted_where_another_audience_is_required()
    {
        await using var host = await _kit.StartAsync();
        var email = await _kit.ActivatedAccountAsync(host);
        var browser = await SessionBrowser.OpenAsync(host);
        using (await browser.SignInAsync(email))
        {
        }

        using var me = await browser.SendAsync(HttpMethod.Get, "/probe/me", null, withCsrf: false);
        using var recipient = await browser.SendAsync(HttpMethod.Get, "/probe/recipient-only", null, withCsrf: false);
        using var platform = await browser.SendAsync(HttpMethod.Get, "/probe/platform-only", null, withCsrf: false);
        using var workspace = await browser.SendAsync(HttpMethod.Get, $"/probe/workspaces/{Guid.CreateVersion7()}/items", null, withCsrf: false);

        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, recipient.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, platform.StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, workspace.StatusCode); // authentication grants no workspace
    }

    [Fact]
    public async Task T10_concurrent_sign_outs_of_one_session_revoke_it_once()
    {
        await using var host = await _kit.StartAsync();
        var email = await _kit.ActivatedAccountAsync(host);
        var browser = await SessionBrowser.OpenAsync(host);
        using (await browser.SignInAsync(email))
        {
        }

        await browser.RefreshCsrfAsync();
        var copies = Enumerable.Range(0, 4).Select(_ => browser.On(host)).ToList();
        var responses = await Task.WhenAll(copies.Select(c => c.SendAsync(HttpMethod.Delete, "/auth/session", null)));

        // One request revokes; the others either also authenticated in time (204, zero rows) or arrive after the revocation,
        // when their session-bound token no longer validates (403 CSRF_INVALID). Never a server error. Since I04-SEC-01/02 a
        // sign-out may also be refused by admission (Revocation bucket, two per account per process): owner-approved
        // (I04-SEC-02 OD-2) as at most two canonical 429s that keep the cookie and revoke nothing.
        var statuses = string.Join(",", responses.Select(static r => (int)r.StatusCode));
        Assert.All(responses, r => Assert.True(r.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests, statuses));
        Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.NoContent);
        var refused = responses.Where(static r => r.StatusCode == HttpStatusCode.TooManyRequests).ToList();
        Assert.True(refused.Count <= 2, statuses);
        Assert.All(refused, static r =>
        {
            Assert.Equal(TimeSpan.FromSeconds(1), r.Headers.RetryAfter?.Delta);
            Assert.False(r.Headers.TryGetValues("Set-Cookie", out var cookies)
                         && cookies.Any(static c => c.StartsWith(SessionBrowser.SessionCookieName, StringComparison.Ordinal)));
        });
        Assert.Equal(1L, await SessionRowsAsync("revoked_at IS NOT NULL"));
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task T9_two_replicas_share_sessions_and_revocation_and_a_restart_changes_nothing()
    {
        var hostA = await _kit.StartAsync(); // the designated key generator
        await using var hostB = await _kit.StartReplicaAsync(); // never generates; uses A's keys from the shared ring
        var email = await _kit.ActivatedAccountAsync(hostA);
        var onA = await SessionBrowser.OpenAsync(hostA);
        using (var signIn = await onA.SignInAsync(email))
        {
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        }

        var cookie = onA.SessionCookie!;
        var onB = onA.On(hostB);
        using (var state = await StateAsync(onB))
        {
            Assert.Equal(HttpStatusCode.OK, state.StatusCode);
        }

        // Restart replica A: the session is still valid there.
        await hostA.DisposeAsync();
        await using var restartedA = await _kit.StartAsync();
        var afterRestart = onA.On(restartedA);
        using (var state = await StateAsync(afterRestart))
        {
            Assert.Equal(HttpStatusCode.OK, state.StatusCode);
        }

        // Sign out on B (a CSRF token from B, the same ring); the cookie is dead on A.
        await onB.RefreshCsrfAsync();
        using (var signOut = await onB.SendAsync(HttpMethod.Delete, "/auth/session", null))
        {
            Assert.Equal(HttpStatusCode.NoContent, signOut.StatusCode);
        }

        afterRestart.SetCookie(SessionBrowser.SessionCookieName, cookie);
        using (var replay = await StateAsync(afterRestart))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        }

        Assert.Single(Directory.EnumerateFiles(_kit.ApiKeys, "key-*.xml")); // one key, from the generator only
    }

    [Fact]
    public async Task T16_a_database_fault_during_validation_is_a_500_never_anonymous()
    {
        await using var host = await _kit.StartAsync();
        var email = await _kit.ActivatedAccountAsync(host);
        var browser = await SessionBrowser.OpenAsync(host);
        using (await browser.SignInAsync(email))
        {
        }

        // A replica whose control database is unreachable, with the same key ring: the cookie unprotects, the lookup fails.
        await using var broken = await _kit.StartAsync(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DocRelayControl"] = "Host=127.0.0.1;Port=1;Database=unreachable;Username=docrelay_control;Timeout=1",
        });
        using var state = await StateAsync(browser.On(broken));

        Assert.Equal(HttpStatusCode.InternalServerError, state.StatusCode);
    }

    [Fact]
    public async Task T17_a_missing_key_directory_fails_closed_and_is_never_created_and_generation_needs_an_explicit_opt_in()
    {
        var missing = Path.Combine(Path.GetTempPath(), "docrelay-i02-missing-" + Guid.NewGuid().ToString("N"));
        await using var host = await _kit.StartAsync(new Dictionary<string, string?> { ["Api:DataProtection:KeyDirectory"] = missing });
        var client = host.CreateClient();

        using var csrf = await client.GetAsync(new Uri("/api/v1/auth/csrf", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, csrf.StatusCode);
        Assert.False(Directory.Exists(missing));

        // A replica that may not generate keys and finds none is not ready either.
        var empty = Directory.CreateTempSubdirectory("docrelay-i02-empty-").FullName;
        try
        {
            await using var follower = await _kit.StartAsync(new Dictionary<string, string?>
            {
                ["Api:DataProtection:KeyDirectory"] = empty,
                ["Api:DataProtection:GenerateKeys"] = "false",
            });
            using var followerCsrf = await follower.CreateClient().GetAsync(new Uri("/api/v1/auth/csrf", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, followerCsrf.StatusCode);

            // A presented session cookie on that replica is unverifiable: 503 where a session is required, never a 500,
            // never 401 (which would read as "signed out"), and anonymous endpoints keep their own 503.
            var presenting = await SessionBrowser.OpenUnreadyAsync(follower);
            presenting.SetCookie(SessionBrowser.SessionCookieName, "CfDJ8" + new string('b', 120));
            using (var state = await presenting.SendAsync(HttpMethod.Get, "/auth/session", null, withCsrf: false))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, state.StatusCode);
                Assert.Equal("SERVICE_UNAVAILABLE", (await state.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
            }

            using (var csrfWithCookie = await presenting.SendAsync(HttpMethod.Get, "/auth/csrf", null, withCsrf: false))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, csrfWithCookie.StatusCode);
            }

            Assert.Empty(Directory.EnumerateFiles(empty));
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }

        // Generation is off by default (owner Decision 1): an instance without the explicit opt-in, on a usable but empty
        // directory, behaves as a replica — not ready, nothing generated. With the opt-in, the same setup is ready and
        // generates exactly one key.
        var unconfigured = Directory.CreateTempSubdirectory("docrelay-i02-default-").FullName;
        try
        {
            await using (var byDefault = await _kit.StartAsync(new Dictionary<string, string?>
            {
                ["Api:DataProtection:KeyDirectory"] = unconfigured,
                ["Api:DataProtection:GenerateKeys"] = SessionTestKit.Unset,
            }))
            {
                using var defaultCsrf = await byDefault.CreateClient().GetAsync(new Uri("/api/v1/auth/csrf", UriKind.Relative), Ct);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, defaultCsrf.StatusCode);
                Assert.Empty(Directory.EnumerateFiles(unconfigured));
            }

            await using var designated = await _kit.StartAsync(new Dictionary<string, string?>
            {
                ["Api:DataProtection:KeyDirectory"] = unconfigured,
                ["Api:DataProtection:GenerateKeys"] = "true",
            });
            using var designatedCsrf = await designated.CreateClient().GetAsync(new Uri("/api/v1/auth/csrf", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, designatedCsrf.StatusCode);
            Assert.Single(Directory.EnumerateFiles(unconfigured, "key-*.xml"));
        }
        finally
        {
            Directory.Delete(unconfigured, recursive: true);
        }

        // A ring that holds only an expired key: the non-generating replica is not ready either (503, never a 500 from
        // inside the framework; security review L-2).
        var expired = Directory.CreateTempSubdirectory("docrelay-i02-expired-").FullName;
        try
        {
            var services = new ServiceCollection();
            services.AddDataProtection().SetApplicationName("DocRelay.Api").PersistKeysToFileSystem(new DirectoryInfo(expired)).DisableAutomaticKeyGeneration();
            await using (var provider = services.BuildServiceProvider())
            {
                provider.GetRequiredService<IKeyManager>().CreateNewKey(DateTimeOffset.UtcNow.AddDays(-10), DateTimeOffset.UtcNow.AddDays(-1));
            }

            await using var stale = await _kit.StartAsync(new Dictionary<string, string?>
            {
                ["Api:DataProtection:KeyDirectory"] = expired,
                ["Api:DataProtection:GenerateKeys"] = "false",
            });
            using var staleCsrf = await stale.CreateClient().GetAsync(new Uri("/api/v1/auth/csrf", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, staleCsrf.StatusCode);
            var presenting = await SessionBrowser.OpenUnreadyAsync(stale);
            presenting.SetCookie(SessionBrowser.SessionCookieName, "CfDJ8" + new string('b', 120));
            using var state = await presenting.SendAsync(HttpMethod.Get, "/auth/session", null, withCsrf: false);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, state.StatusCode);
            Assert.Single(Directory.EnumerateFiles(expired)); // nothing generated
        }
        finally
        {
            Directory.Delete(expired, recursive: true);
        }
    }

    [Fact]
    public async Task T6_account_quotas_count_known_and_unknown_emails_alike_and_block_even_the_right_password()
    {
        await using var host = await _kit.StartAsync(new Dictionary<string, string?> { ["Identity:RateLimits:SignInAccountClient:PermitLimit"] = "3" });
        var known = await _kit.ActivatedAccountAsync(host);
        var unknown = SessionTestKit.NewEmail();

        foreach (var email in new[] { known, unknown })
        {
            var browser = await SessionBrowser.OpenAsync(host, "198.51.100.7");
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                using var refused = await browser.SignInAsync(email, "a wrong passphrase");
                Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            }

            using var limited = await browser.SignInAsync(email); // the right password for the known account
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
            Assert.Equal("RATE_LIMITED", (await JsonAsync(limited)).GetProperty("code").GetString());
        }

        Assert.Equal(0L, await SessionRowsAsync());

        // Another client address is a different (account, client) partition: the user can still sign in.
        var elsewhere = await SessionBrowser.OpenAsync(host, "198.51.100.8");
        using var signIn = await elsewhere.SignInAsync(known);
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
    }

    [Fact]
    public async Task T5_the_account_ceiling_and_the_client_quota_hold_across_clients_and_replicas()
    {
        var limits = new Dictionary<string, string?>
        {
            ["Identity:RateLimits:SignInAccount:PermitLimit"] = "4",
            ["Identity:RateLimits:SignIn:PermitLimit"] = "1000",
        };
        await using var hostA = await _kit.StartAsync(limits);
        await using var hostB = await _kit.StartReplicaAsync(limits);
        var email = await _kit.ActivatedAccountAsync(hostA);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
        {
            var browser = await SessionBrowser.OpenAsync(i % 2 == 0 ? hostA : hostB, $"192.0.2.{10 + i}");
            using var response = await browser.SignInAsync(email, "a wrong passphrase");
            statuses.Add(response.StatusCode);
        }

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized,
            HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests], statuses);

        // The per-client quota: one address, many accounts.
        await using var hostC = await _kit.StartAsync(new Dictionary<string, string?> { ["Identity:RateLimits:SignIn:PermitLimit"] = "2" });
        var client = await SessionBrowser.OpenAsync(hostC, "192.0.2.99");
        var clientStatuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            using var response = await client.SignInAsync(SessionTestKit.NewEmail());
            clientStatuses.Add(response.StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, clientStatuses[^1]);
    }

    [Fact]
    public async Task T23_no_password_email_cookie_or_handle_reaches_any_log_event()
    {
        await using var host = await _kit.StartAsync();
        var email = await _kit.ActivatedAccountAsync(host);
        var browser = await SessionBrowser.OpenAsync(host);
        using (await browser.SignInAsync(email, "a wrong sentinel passphrase 7f3a"))
        using (await browser.SignInAsync(email))
        {
        }

        var cookie = browser.SessionCookie!;
        await browser.RefreshCsrfAsync();
        var token = browser.CsrfToken!;
        using (await browser.SendAsync(HttpMethod.Delete, "/auth/session", null))
        {
        }

        Assert.NotEmpty(_kit.Logs.Of(44001));
        foreach (var line in _kit.Logs.Lines)
        {
            foreach (var secret in new[] { email, SessionTestKit.Passphrase, "sentinel passphrase 7f3a", cookie, token })
            {
                Assert.DoesNotContain(secret, line, StringComparison.OrdinalIgnoreCase);
            }
        }

        // The raw handle inside the cookie is never known to the test, only its stored SHA-256: hash every
        // handle-shaped token (43 base64url characters) in the log and compare with the stored hashes.
        var stored = (await Admin.ScalarAsync<string>(_kit.Db, "SELECT string_agg(encode(secret_hash, 'hex'), ',') FROM identity.sessions")).Split(',');
        Assert.NotEmpty(stored);
        var logged = _kit.Logs.Lines
            .SelectMany(line => System.Text.RegularExpressions.Regex.Matches(line, "[A-Za-z0-9_-]{43}").Select(match => match.Value))
            .Select(DocRelay.Identity.Infrastructure.Sessions.SessionStore.HandleHash)
            .OfType<byte[]>()
            .Select(Convert.ToHexStringLower);
        Assert.Empty(logged.Intersect(stored));
    }
}
