using System.Net;
using DocRelay.Identity.Application.Sessions;
using DocRelay.Identity.Domain.Mfa;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// I04-T01 (design revision 3.1 §5–§8; ADR-015 A11; CR-I04-01) through the real API, PostgreSQL 17.8 and the runtime roles:
/// sign-in challenges (CH-1, CH-2, CH-3, CH-5, CK-1, MF-1, PS-1), TOTP replay (TO-2, TO-3, TO-4), recovery codes (RC-2,
/// RC-3, RC-4), enrolment (EN-1, EN-2, EN-3), disable (DI-1..DI-4), step-up (SU-1, SU-3, SU-4, SU-6, SU-7, SU-9), the
/// budgets (RL-1, RL-3..RL-7), own sessions (SE-1, ST-1, CS-1), lifetimes (LT-1, LT-2), the ring (DP-1a, DP-1b), repeat
/// behaviour (RP-1..RP-5), faults (FX-1) and log hygiene (LG-1, LG-2). The races and abuse rows are I04-T03's.
/// </summary>
public sealed class MfaTests(PostgresFixture fixture) : IAsyncLifetime
{
    private MfaTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await MfaTestKit.CreateAsync(fixture, nameof(MfaTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private static Dictionary<string, object?> StepUpBody(string action) => new() { ["action"] = action, ["password"] = SessionTestKit.Passphrase };

    private Task<HttpResponseMessage> Disable(SessionBrowser browser, string code) =>
        browser.SendAsync(HttpMethod.Post, "/me/mfa/disable", new { code });

    private async Task<long> BudgetFailuresAsync(string email, string factor) => await _kit.CountAsync("""
        SELECT coalesce((SELECT b.failures FROM identity.mfa_failure_budgets b JOIN identity.users u ON u.id = b.user_id
                         WHERE u.normalized_email = upper($1) AND b.factor = $2), 0)::bigint
        """, email, factor);

    /// <summary>CH-1, CK-1, PS-1: a correct password gives a bound challenge, never a session; a code completes sign-in.</summary>
    [Fact]
    public async Task CH_1_an_mfa_account_gets_a_bound_challenge_and_completes_sign_in_with_a_code()
    {
        var enrolled = await _kit.EnrolledAsync();
        var sessionsBefore = await _kit.CountAsync("SELECT count(*) FROM identity.sessions");
        var presented = await _kit.SignedInAsync(); // another account's valid session in the same browser (PS-1)
        var (browser, challenge) = await _kit.ChallengedAsync(enrolled.Email, browser: presented.Browser);
        Assert.Equal(sessionsBefore + 1, await _kit.CountAsync("SELECT count(*) FROM identity.sessions")); // only the presented one
        Assert.NotNull(browser.Cookies.GetValueOrDefault("__Host-dr-mfa"));

        using var verified = await MfaTestKit.VerifyAsync(browser, challenge, await _kit.CodeAsync(enrolled.Secret));
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        Assert.Equal("authenticated", (await MfaTestKit.JsonAsync(verified)).GetProperty("state").GetString());
        var cookie = MfaTestKit.SetCookie(verified, "__Host-dr-mfa")!;
        Assert.Contains("expires=Thu, 01 Jan 1970", cookie, StringComparison.OrdinalIgnoreCase); // the challenge cookie is deleted
        Assert.NotNull(MfaTestKit.SetCookie(verified, SessionBrowser.SessionCookieName));
        Assert.Equal(0L, await _kit.ValidSessionsAsync(presented.Email)); // the presented session was revoked (rotation)
        using var state = await browser.SendAsync(HttpMethod.Get, "/auth/session", null, withCsrf: false);
        Assert.Equal(HttpStatusCode.OK, state.StatusCode);
        Assert.Equal(await _kit.UserIdAsync(enrolled.Email), (await MfaTestKit.JsonAsync(state)).GetProperty("userId").GetGuid());

        // The challenge is single use (a fresh CSRF token: tokens are bound to the session).
        await browser.RefreshCsrfAsync();
        using var again = await MfaTestKit.VerifyAsync(browser, challenge, await _kit.CodeAsync(enrolled.Secret));
        Assert.Equal(HttpStatusCode.Unauthorized, again.StatusCode);
    }

    /// <summary>CK-1: the challenge cookie's attributes.</summary>
    [Fact]
    public async Task CK_1_the_challenge_cookie_is_host_only_strict_and_short_lived()
    {
        var enrolled = await _kit.EnrolledAsync();
        var browser = await SessionBrowser.OpenAsync(_kit.Host);
        using var response = await browser.SignInAsync(enrolled.Email);
        var cookie = MfaTestKit.SetCookie(response, "__Host-dr-mfa")!;
        foreach (var attribute in new[] { "path=/", "secure", "samesite=strict", "httponly", "max-age=300" })
        {
            Assert.Contains(attribute, cookie, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>CH-2: the challenge id without the browser's cookie, or with another browser's cookie, is refused and not counted.</summary>
    [Fact]
    public async Task CH_2_a_challenge_is_bound_to_the_browser_that_started_it()
    {
        var enrolled = await _kit.EnrolledAsync();
        var (owner, challenge) = await _kit.ChallengedAsync(enrolled.Email);
        var (other, _) = await _kit.ChallengedAsync(enrolled.Email);
        var stranger = await SessionBrowser.OpenAsync(_kit.Host);

        using (var noCookie = await MfaTestKit.VerifyAsync(stranger, challenge, await _kit.CodeAsync(enrolled.Secret)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, noCookie.StatusCode);
        }

        using (var wrongCookie = await MfaTestKit.VerifyAsync(other, challenge, await _kit.CodeAsync(enrolled.Secret)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, wrongCookie.StatusCode);
        }

        Assert.Equal(0L, await _kit.CountAsync("SELECT failed_attempts::bigint FROM identity.mfa_challenges WHERE id = $1", challenge));
        Assert.Equal(0L, await BudgetFailuresAsync(enrolled.Email, "totp"));
        using var own = await MfaTestKit.VerifyAsync(owner, challenge, await _kit.CodeAsync(enrolled.Secret));
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
    }

    /// <summary>
    /// CH-3: five failures end a challenge (shown with recovery-shaped codes: the TOTP budget's cooldowns would stop TOTP
    /// guesses before the fifth); an expired challenge is refused; every refusal is the same 401.
    /// </summary>
    [Fact]
    public async Task CH_3_five_failures_or_the_expiry_end_a_challenge()
    {
        var enrolled = await _kit.EnrolledAsync();
        var (browser, challenge) = await _kit.ChallengedAsync(enrolled.Email);
        var bodies = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < 5; i++)
        {
            using var wrong = await MfaTestKit.VerifyAsync(browser, challenge, "AAAAAAAAAAA" + i);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            bodies.Add(await MfaTestKit.CodeOfAsync(wrong) ?? "");
            // CK-1: only the terminal (5th) failure deletes the challenge cookie; earlier ones leave it for a retry.
            var cookie = MfaTestKit.SetCookie(wrong, DocRelay.Identity.Endpoints.Sessions.MfaChallengeCookie.Name);
            if (i < 4)
            {
                Assert.Null(cookie);
            }
            else
            {
                Assert.Contains("expires=Thu, 01 Jan 1970", cookie, StringComparison.OrdinalIgnoreCase);
            }
        }

        Assert.Equal(["INVALID_CREDENTIALS"], bodies);
        Assert.Equal(5L, await _kit.CountAsync("SELECT failed_attempts::bigint FROM identity.mfa_challenges WHERE id = $1", challenge));
        _kit.Time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1)); // past the recovery cooldown that the 5th failure started
        using (var dead = await MfaTestKit.VerifyAsync(browser, challenge, enrolled.RecoveryCodes[0]))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, dead.StatusCode);
        }

        var (fresh, next) = await _kit.ChallengedAsync(enrolled.Email);
        _kit.Time.Advance(MfaLifetimesFor.Challenge + TimeSpan.FromSeconds(1));
        using var expired = await MfaTestKit.VerifyAsync(fresh, next, await _kit.CurrentCodeAsync(enrolled.Secret));
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.Contains("expires=Thu, 01 Jan 1970", MfaTestKit.SetCookie(expired, DocRelay.Identity.Endpoints.Sessions.MfaChallengeCookie.Name), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_challenges WHERE consumed_at IS NOT NULL AND id = $1", next));
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_recovery_codes WHERE used_at IS NOT NULL"));
    }

    /// <summary>CH-5: a security-stamp rotation after the challenge was issued kills it, even with a valid code.</summary>
    [Fact]
    public async Task CH_5_a_challenge_is_bound_to_the_account_stamp()
    {
        var enrolled = await _kit.EnrolledAsync();
        var (browser, challenge) = await _kit.ChallengedAsync(enrolled.Email);
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.users SET security_stamp = 'ROTATED-FOR-CH-5' WHERE normalized_email = upper($1)", enrolled.Email);
        using var refused = await MfaTestKit.VerifyAsync(browser, challenge, await _kit.CodeAsync(enrolled.Secret));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(0L, await _kit.ValidSessionsAsync(enrolled.Email));
    }

    /// <summary>MF-1: MFA is decided fail-closed: an active authenticator with the flag off still gets a challenge.</summary>
    [Fact]
    public async Task MF_1_an_active_authenticator_alone_requires_the_second_factor()
    {
        var enrolled = await _kit.EnrolledAsync();
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.users SET two_factor_enabled = false WHERE normalized_email = upper($1)", enrolled.Email);
        var (_, challenge) = await _kit.ChallengedAsync(enrolled.Email);
        Assert.NotEqual(Guid.Empty, challenge);
        using var status = await enrolled.Browser.SendAsync(HttpMethod.Get, "/me/mfa", null, withCsrf: false);
        Assert.True((await MfaTestKit.JsonAsync(status)).GetProperty("enabled").GetBoolean()); // ST-1 reads the same rule
    }

    /// <summary>TO-2, TO-3, TO-4: a step takes effect once across sign-in and step-up; an earlier step is refused.</summary>
    [Fact]
    public async Task TO_2_a_totp_step_is_accepted_once_across_operations_and_earlier_steps_never()
    {
        var enrolled = await _kit.EnrolledAsync();
        var (browser, challenge) = await _kit.ChallengedAsync(enrolled.Email);
        var code = await _kit.CodeAsync(enrolled.Secret);
        using (var signedIn = await MfaTestKit.VerifyAsync(browser, challenge, code))
        {
            Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        }

        await browser.RefreshCsrfAsync();
        using (var replay = await _kit.StepUpAsync(browser, StepUpActions.MfaSetup, code: code))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, replay.StatusCode); // the same step at step-up (TO-2)
        }

        // TO-4: the previous step (still within the ±1 tolerance) is refused after a later one took effect.
        var earlierStep = Totp.StepAt(await _kit.NowAsync()) - 1;
        var earlier = Totp.Code(enrolled.Secret, earlierStep);
        var (b2, c2) = await _kit.ChallengedAsync(enrolled.Email);
        using var older = await MfaTestKit.VerifyAsync(b2, c2, earlier);
        Assert.Equal(HttpStatusCode.Unauthorized, older.StatusCode);
    }

    /// <summary>RC-3: a recovery code signs in once; it is refused afterwards at sign-in, step-up and disable.</summary>
    [Fact]
    public async Task RC_3_a_recovery_code_has_exactly_one_effect()
    {
        var enrolled = await _kit.EnrolledAsync();
        Assert.Equal(10, enrolled.RecoveryCodes.Count);
        Assert.All(enrolled.RecoveryCodes, static c => Assert.True(SecondFactorShape.IsRecoveryCode(c)));
        var code = enrolled.RecoveryCodes[3];
        var (browser, challenge) = await _kit.ChallengedAsync(enrolled.Email);
        using (var signedIn = await MfaTestKit.VerifyAsync(browser, challenge, code))
        {
            Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        }

        await browser.RefreshCsrfAsync();
        var (b2, c2) = await _kit.ChallengedAsync(enrolled.Email);
        using (var again = await MfaTestKit.VerifyAsync(b2, c2, code))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, again.StatusCode);
        }

        using (var atStepUp = await _kit.StepUpAsync(browser, StepUpActions.MfaSetup, code: code))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, atStepUp.StatusCode);
        }

        using (var granted = await _kit.StepUpAsync(browser, StepUpActions.MfaDisable))
        {
            Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        }

        using (var atDisable = await Disable(browser, code))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, atDisable.StatusCode);
        }

        // Stored only as salted PBKDF2 hashes; never the code (RC-2 at the database).
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_recovery_codes WHERE code_hash LIKE '%' || $1 || '%'", code));
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_recovery_codes WHERE used_at IS NOT NULL"));
    }

    /// <summary>RC-4: the API refuses anything but the two shapes (400), with no effect.</summary>
    [Theory]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("Ab3-_xYz09Q=")]
    [InlineData("Ab3 _xYz09Qk")]
    [InlineData("Ab3-_xYz09QkK")]
    public async Task RC_4_malformed_codes_are_400(string code)
    {
        var enrolled = await _kit.EnrolledAsync();
        var (browser, challenge) = await _kit.ChallengedAsync(enrolled.Email);
        using var response = await MfaTestKit.VerifyAsync(browser, challenge, code);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION_FAILED", await MfaTestKit.CodeOfAsync(response));
        Assert.Equal(0L, await _kit.CountAsync("SELECT failed_attempts::bigint FROM identity.mfa_challenges WHERE id = $1", challenge));
    }

    /// <summary>EN-1, LT-1: enrolment revokes every other session and replaces the current one with the same absolute expiry.</summary>
    [Fact]
    public async Task EN_1_enrolment_invalidates_other_sessions_and_keeps_the_absolute_expiry()
    {
        var (email, browser) = await _kit.SignedInAsync(rememberMe: true);
        var other = await SessionBrowser.OpenAsync(_kit.Host);
        using (var second = await other.SignInAsync(email))
        {
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        }

        var expiryBefore = await Admin.ScalarAsync<DateTimeOffset>(_kit.Db, """
            SELECT max(s.expires_at) FROM identity.sessions s JOIN identity.users u ON u.id = s.user_id
            WHERE u.normalized_email = upper($1) AND s.persistent
            """, email);
        var (setupId, secret) = await _kit.BeginSetupAsync(browser);
        using (var confirmed = await browser.SendAsync(HttpMethod.Post, "/me/mfa/confirm", new { setupId, code = await _kit.CodeAsync(secret) }))
        {
            Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
            Assert.NotNull(MfaTestKit.SetCookie(confirmed, SessionBrowser.SessionCookieName)); // the replacement
        }

        using (var stale = await other.SendAsync(HttpMethod.Get, "/auth/session", null, withCsrf: false))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        }

        Assert.Equal(1L, await _kit.ValidSessionsAsync(email));
        Assert.Equal(expiryBefore, await Admin.ScalarAsync<DateTimeOffset>(_kit.Db, """
            SELECT s.expires_at FROM identity.sessions s JOIN identity.users u ON u.id = s.user_id
            WHERE u.normalized_email = upper($1) AND s.revoked_at IS NULL AND s.security_stamp_hash = sha256(convert_to(u.security_stamp, 'UTF8'))
            """, email));
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.sessions s JOIN identity.users u ON u.id = s.user_id WHERE u.normalized_email = upper($1) AND s.revoked_at IS NULL AND s.persistent", email));
        using var state = await browser.SendAsync(HttpMethod.Get, "/me/mfa", null, withCsrf: false);
        Assert.True((await MfaTestKit.JsonAsync(state)).GetProperty("enabled").GetBoolean());
    }

    /// <summary>EN-2, SU-1: setup needs a live grant of this session for exactly mfa.setup, used once, within five minutes.</summary>
    [Fact]
    public async Task EN_2_setup_consumes_a_session_and_action_bound_grant_once()
    {
        var (_, browser) = await _kit.SignedInAsync();
        using (var none = await browser.SendAsync(HttpMethod.Post, "/me/mfa/setup", null))
        {
            Assert.Equal(HttpStatusCode.Forbidden, none.StatusCode);
            Assert.Equal("STEP_UP_REQUIRED", await MfaTestKit.CodeOfAsync(none));
        }

        using (var wrongAction = await _kit.StepUpAsync(browser, StepUpActions.MfaDisable))
        {
            Assert.Equal(HttpStatusCode.OK, wrongAction.StatusCode);
        }

        using (var stillNone = await browser.SendAsync(HttpMethod.Post, "/me/mfa/setup", null))
        {
            Assert.Equal(HttpStatusCode.Forbidden, stillNone.StatusCode);
        }

        // Another session's grant does not count.
        var (_, otherBrowser) = await _kit.SignedInAsync();
        using (var foreign = await _kit.StepUpAsync(otherBrowser, StepUpActions.MfaSetup))
        {
            Assert.Equal(HttpStatusCode.OK, foreign.StatusCode);
        }

        using (var foreignUse = await browser.SendAsync(HttpMethod.Post, "/me/mfa/setup", null))
        {
            Assert.Equal(HttpStatusCode.Forbidden, foreignUse.StatusCode);
        }

        // Inside the five minutes: once; expired: refused.
        using (var granted = await _kit.StepUpAsync(browser, StepUpActions.MfaSetup))
        {
            var body = await MfaTestKit.JsonAsync(granted);
            Assert.Equal(StepUpActions.MfaSetup, body.GetProperty("action").GetString());
        }

        _kit.Time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(5));
        using (var inside = await browser.SendAsync(HttpMethod.Post, "/me/mfa/setup", null))
        {
            Assert.Equal(HttpStatusCode.OK, inside.StatusCode);
        }

        using (var twice = await browser.SendAsync(HttpMethod.Post, "/me/mfa/setup", null))
        {
            Assert.Equal(HttpStatusCode.Forbidden, twice.StatusCode);
        }

        using (var granted = await _kit.StepUpAsync(browser, StepUpActions.MfaSetup))
        {
            Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        }

        _kit.Time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        using var outside = await browser.SendAsync(HttpMethod.Post, "/me/mfa/setup", null);
        Assert.Equal(HttpStatusCode.Forbidden, outside.StatusCode);
    }

    /// <summary>EN-3: a setup belongs to the session that started it and expires.</summary>
    [Fact]
    public async Task EN_3_a_setup_is_bound_to_its_session_and_expires()
    {
        var (email, browser) = await _kit.SignedInAsync();
        var (setupId, secret) = await _kit.BeginSetupAsync(browser);
        var other = await SessionBrowser.OpenAsync(_kit.Host);
        using (var signedIn = await other.SignInAsync(email))
        {
            Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        }

        await other.RefreshCsrfAsync();
        using (var foreign = await other.SendAsync(HttpMethod.Post, "/me/mfa/confirm", new { setupId, code = await _kit.CodeAsync(secret) }))
        {
            Assert.Equal(HttpStatusCode.Conflict, foreign.StatusCode);
        }

        _kit.Time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        using var expired = await browser.SendAsync(HttpMethod.Post, "/me/mfa/confirm", new { setupId, code = await _kit.CurrentCodeAsync(secret) });
        Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_authenticators"));
    }

    /// <summary>DI-1: option A with a TOTP; then again with a recovery code after re-enrolment; other sessions die; codes revoked.</summary>
    [Fact]
    public async Task DI_1_disable_with_a_password_step_up_and_a_code_in_the_request()
    {
        var enrolled = await _kit.EnrolledAsync();
        var other = (await _kit.ChallengedAsync(enrolled.Email)).Browser;
        using (var granted = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaDisable))
        {
            Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        }

        using (var disabled = await Disable(enrolled.Browser, await _kit.CodeAsync(enrolled.Secret)))
        {
            Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
            Assert.NotNull(MfaTestKit.SetCookie(disabled, SessionBrowser.SessionCookieName));
        }

        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_recovery_codes WHERE used_at IS NULL AND revoked_at IS NULL"));
        Assert.Equal(1L, await _kit.ValidSessionsAsync(enrolled.Email));
        await enrolled.Browser.RefreshCsrfAsync();
        using (var status = await enrolled.Browser.SendAsync(HttpMethod.Get, "/me/mfa", null, withCsrf: false))
        {
            Assert.False((await MfaTestKit.JsonAsync(status)).GetProperty("enabled").GetBoolean());
        }

        // Sign-in no longer asks for a second factor.
        using (var plain = await (await SessionBrowser.OpenAsync(_kit.Host)).SignInAsync(enrolled.Email))
        {
            Assert.Equal("authenticated", (await MfaTestKit.JsonAsync(plain)).GetProperty("state").GetString());
        }

        Assert.NotNull(other);
        var again = await _kit.EnrolledAsync();
        using (var granted = await _kit.StepUpAsync(again.Browser, StepUpActions.MfaDisable))
        {
            Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        }

        using var byRecovery = await Disable(again.Browser, again.RecoveryCodes[0]);
        Assert.Equal(HttpStatusCode.NoContent, byRecovery.StatusCode);
    }

    /// <summary>DI-2, DI-3: no, a consumed or an expired grant is 403 and the code is never evaluated (its step stays unburnt).</summary>
    [Fact]
    public async Task DI_2_disable_needs_a_live_grant_checked_before_the_code()
    {
        var enrolled = await _kit.EnrolledAsync();
        var code = await _kit.CodeAsync(enrolled.Secret);
        using (var none = await Disable(enrolled.Browser, code))
        {
            Assert.Equal(HttpStatusCode.Forbidden, none.StatusCode);
            Assert.Equal("STEP_UP_REQUIRED", await MfaTestKit.CodeOfAsync(none));
        }

        Assert.Equal(0L, await BudgetFailuresAsync(enrolled.Email, "totp"));
        using (var granted = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaDisable))
        {
            Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        }

        _kit.Time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        using (var expired = await Disable(enrolled.Browser, await _kit.CurrentCodeAsync(enrolled.Secret)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, expired.StatusCode);
        }

        // The step of DI-3's correct code was never burnt: it still signs in.
        var (browser, challenge) = await _kit.ChallengedAsync(enrolled.Email);
        using var signIn = await MfaTestKit.VerifyAsync(browser, challenge, await _kit.CurrentCodeAsync(enrolled.Secret));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
    }

    /// <summary>DI-4, RL-4: each wrong disable code commits one failure; the grant survives; cooldowns apply; MFA stays on.</summary>
    [Fact]
    public async Task DI_4_wrong_codes_at_disable_spend_the_budget_and_change_nothing_else()
    {
        var enrolled = await _kit.EnrolledAsync();
        using (var granted = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaDisable))
        {
            Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        }

        for (var i = 1; i <= 2; i++)
        {
            using var wrong = await Disable(enrolled.Browser, "000000");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
            Assert.Equal(i, await BudgetFailuresAsync(enrolled.Email, "totp"));
        }

        using (var third = await Disable(enrolled.Browser, "000000"))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, third.StatusCode);
        }

        using (var cooled = await Disable(enrolled.Browser, "000000"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, cooled.StatusCode); // the 3rd failure started a 1-minute cooldown
            Assert.True(int.Parse(cooled.Headers.GetValues("Retry-After").Single(), System.Globalization.CultureInfo.InvariantCulture) is > 0 and <= 60);
        }

        Assert.Equal(3L, await BudgetFailuresAsync(enrolled.Email, "totp"));
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.step_up_grants WHERE action = 'mfa.disable' AND consumed_at IS NULL AND superseded_at IS NULL"));
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_authenticators WHERE disabled_at IS NULL"));
        // A wrong recovery code moves only the recovery budget.
        using (var wrongRecovery = await Disable(enrolled.Browser, "AAAAAAAAAAAA"))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongRecovery.StatusCode);
        }

        Assert.Equal((3L, 1L), (await BudgetFailuresAsync(enrolled.Email, "totp"), await BudgetFailuresAsync(enrolled.Email, "recovery")));
    }

    /// <summary>
    /// RL-1, RL-3, RL-5, RL-7: ten TOTP failures end the window's TOTP budget for every operation; success, new challenges
    /// and new sessions reset nothing; recovery codes still work; every limit is the canonical 429 with Retry-After.
    /// </summary>
    [Fact]
    public async Task RL_1_ten_totp_failures_end_the_budget_and_nothing_but_the_window_resets_it()
    {
        var enrolled = await _kit.EnrolledAsync();
        var cooldowns = new[] { 0, 0, 1, 5, 15, 30, 60, 120, 240 };
        for (var failure = 1; failure <= 10; failure++)
        {
            var (browser, challenge) = await _kit.ChallengedAsync(enrolled.Email); // a new challenge each time (it resets nothing)
            using var wrong = await MfaTestKit.VerifyAsync(browser, challenge, "000000");
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            if (failure < 10)
            {
                _kit.Time.Advance(TimeSpan.FromMinutes(cooldowns[failure - 1]) + TimeSpan.FromSeconds(1));
            }

            if (failure == 5)
            {
                // A success in between resets nothing (RL-3).
                var (ok, okChallenge) = await _kit.ChallengedAsync(enrolled.Email);
                using var success = await MfaTestKit.VerifyAsync(ok, okChallenge, await _kit.CodeAsync(enrolled.Secret));
                _kit.AssertStatus(HttpStatusCode.OK, success);
                Assert.Equal(5L, await BudgetFailuresAsync(enrolled.Email, "totp"));
            }
        }

        Assert.Equal(10L, await BudgetFailuresAsync(enrolled.Email, "totp"));
        var (b, c) = await _kit.ChallengedAsync(enrolled.Email);
        using (var limited = await MfaTestKit.VerifyAsync(b, c, await _kit.CodeAsync(enrolled.Secret)))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode); // even the right code
            Assert.Equal("RATE_LIMITED", await MfaTestKit.CodeOfAsync(limited));
            Assert.True(long.Parse(limited.Headers.GetValues("Retry-After").Single(), System.Globalization.CultureInfo.InvariantCulture) > 3600);
        }

        // RL-5: the recovery budget is separate.
        using (var recovered = await MfaTestKit.VerifyAsync(b, c, enrolled.RecoveryCodes[0]))
        {
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        }

        Assert.Equal(10L, await BudgetFailuresAsync(enrolled.Email, "totp"));
    }

    /// <summary>RL-6: no 429 after the sign-in password check: spent budgets do not change signIn's answers.</summary>
    [Fact]
    public async Task RL_6_sign_in_answers_do_not_depend_on_spent_budgets()
    {
        var enrolled = await _kit.EnrolledAsync();
        var userId = await _kit.UserIdAsync(enrolled.Email);
        await Admin.ExecAsync(_kit.Db, """
            INSERT INTO identity.mfa_failure_budgets (user_id, factor, window_started_at, failures, cooldown_until)
            VALUES ($1, 'totp', clock_timestamp(), 10, NULL), ($1, 'recovery', clock_timestamp(), 20, NULL)
            """, userId);
        using (var wrong = await (await SessionBrowser.OpenAsync(_kit.Host)).SignInAsync(enrolled.Email, "a different passphrase"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        var (browser, challenge) = await _kit.ChallengedAsync(enrolled.Email); // the right password: still just a challenge
        var stranger = await SessionBrowser.OpenAsync(_kit.Host);
        using var idOnly = await MfaTestKit.VerifyAsync(stranger, challenge, await _kit.CodeAsync(enrolled.Secret));
        Assert.Equal(HttpStatusCode.Unauthorized, idOnly.StatusCode); // never the account's 429
        using var owner = await MfaTestKit.VerifyAsync(browser, challenge, await _kit.CodeAsync(enrolled.Secret));
        Assert.Equal(HttpStatusCode.TooManyRequests, owner.StatusCode);
    }

    /// <summary>SU-3, SU-6, RL-4: a wrong password with the right TOTP and a right password with a wrong TOTP are the same 422; the step is not burnt.</summary>
    [Fact]
    public async Task SU_3_wrong_factors_are_one_answer_and_burn_nothing()
    {
        var enrolled = await _kit.EnrolledAsync();
        var code = await _kit.CodeAsync(enrolled.Secret);
        using var wrongPassword = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaSetup, "a different passphrase", code);
        using var wrongCode = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaSetup, code: "000000");
        Assert.Equal((HttpStatusCode.UnprocessableEntity, HttpStatusCode.UnprocessableEntity), (wrongPassword.StatusCode, wrongCode.StatusCode));
        var (a, b) = ((await MfaTestKit.JsonAsync(wrongPassword)).GetProperty("errors").GetRawText(), (await MfaTestKit.JsonAsync(wrongCode)).GetProperty("errors").GetRawText());
        Assert.Equal(a, b);
        Assert.Contains("credentials", a, StringComparison.Ordinal);
        Assert.Equal(1L, await BudgetFailuresAsync(enrolled.Email, "totp")); // only the wrong code counted
        using var stillGood = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaSetup, code: code);
        Assert.Equal(HttpStatusCode.OK, stillGood.StatusCode); // the step of the wrong-password attempt was not burnt
    }

    /// <summary>SU-4: a grant dies with its session's validity: a stamp rotation, the idle limit, the absolute expiry.</summary>
    [Fact]
    public async Task SU_4_a_grant_needs_its_session_valid_when_it_is_consumed()
    {
        var (email, browser) = await _kit.SignedInAsync();
        using (var granted = await _kit.StepUpAsync(browser, StepUpActions.MfaSetup))
        {
            Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        }

        var userId = await _kit.UserIdAsync(email);
        var session = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT session_id FROM identity.step_up_grants WHERE user_id = $1", userId);
        await using var store = _kit.Host.Services.CreateAsyncScope();
        var mfa = store.ServiceProvider.GetRequiredService<DocRelay.Identity.Application.Mfa.IMfaStore>();
        var transaction = store.ServiceProvider.GetRequiredService<DocRelay.BuildingBlocks.Application.Transactions.IControlPlaneTransaction>();
        async Task<bool> HasGrantAsync() => await transaction.ExecuteAsync(DocRelay.BuildingBlocks.Application.Transactions.ControlPlaneTransactionOptions.UnscopedRollbackOnly,
            async ct =>
            {
                var account = (await mfa.FindAccountAsync(userId, ct))!;
                var now = await _kit.NowAsync();
                return DocRelay.BuildingBlocks.Application.Transactions.TransactionOutcome.Rollback(
                    await mfa.HasGrantAsync(new(session, StepUpActions.MfaSetup, null), DocRelay.Identity.Application.Mfa.SessionValidity.For(account, now), ct));
            }, TestContext.Current.CancellationToken);

        Assert.True(await HasGrantAsync());
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET last_seen_at = clock_timestamp() - interval '31 minutes' WHERE id = $1", session);
        Assert.False(await HasGrantAsync()); // idle
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET last_seen_at = clock_timestamp() WHERE id = $1", session);
        Assert.True(await HasGrantAsync());
        // Past the absolute expiry (the earliest one the table allows), recently seen: only the expiry refuses.
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET expires_at = created_at + interval '1 microsecond', last_seen_at = created_at WHERE id = $1", session);
        Assert.False(await HasGrantAsync());
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET expires_at = clock_timestamp() + interval '1 hour', last_seen_at = clock_timestamp() WHERE id = $1", session);
        Assert.True(await HasGrantAsync());
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.users SET security_stamp = 'ROTATED-FOR-SU-4' WHERE id = $1", userId);
        Assert.False(await HasGrantAsync()); // stamp-invalidated, not revoked
        using var refused = await browser.SendAsync(HttpMethod.Get, "/auth/session", null, withCsrf: false);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode); // the session itself is gone too
    }

    /// <summary>SU-7, SU-9: factor rules at step-up and the budget read before the password during a cooldown.</summary>
    [Fact]
    public async Task SU_7_step_up_factor_rules_and_the_cooldown_before_the_password()
    {
        var (_, plain) = await _kit.SignedInAsync();
        using (var codeWithoutMfa = await _kit.StepUpAsync(plain, StepUpActions.MfaSetup, code: "123456"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, codeWithoutMfa.StatusCode);
        }

        using (var resource = await _kit.StepUpAsync(plain, StepUpActions.MfaSetup, resource: Guid.CreateVersion7()))
        {
            Assert.Equal(HttpStatusCode.BadRequest, resource.StatusCode); // SU-8: a resource for a resource-free action
        }

        using (var unknown = await _kit.StepUpAsync(plain, "workspace.delete"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        }

        var enrolled = await _kit.EnrolledAsync();
        using (var missing = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaSetup))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode); // the factor is required with MFA on
        }

        using (var forDisable = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaDisable, code: await _kit.CodeAsync(enrolled.Secret)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, forDisable.StatusCode); // option A: no factor at step-up for mfa.disable
        }

        for (var i = 0; i < 3; i++)
        {
            using var wrong = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaSetup, code: "000000");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        }

        // SU-9: during the cooldown, a right and a wrong password get the same 429; the password is not evaluated.
        using var rightPassword = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaSetup, code: "000000");
        using var wrongPassword = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaSetup, "a different passphrase", "000000");
        Assert.Equal((HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests), (rightPassword.StatusCode, wrongPassword.StatusCode));
    }

    /// <summary>SE-1, CS-1: own valid sessions only, paged; revoking another user's id is 404; revoking the current one clears it.</summary>
    [Fact]
    public async Task SE_1_list_and_revoke_own_sessions()
    {
        var (email, browser) = await _kit.SignedInAsync();
        var second = await SessionBrowser.OpenAsync(_kit.Host);
        using (var s2 = await second.SignInAsync(email))
        {
            Assert.Equal(HttpStatusCode.OK, s2.StatusCode);
        }

        var (_, stranger) = await _kit.SignedInAsync();
        using var page1 = await browser.SendAsync(HttpMethod.Get, "/me/sessions?limit=1", null, withCsrf: false);
        var first = await MfaTestKit.JsonAsync(page1);
        Assert.Single(first.GetProperty("items").EnumerateArray());
        var cursor = first.GetProperty("nextCursor").GetString()!;
        using var page2 = await browser.SendAsync(HttpMethod.Get, "/me/sessions?limit=1&cursor=" + Uri.EscapeDataString(cursor), null, withCsrf: false);
        var items = first.GetProperty("items").EnumerateArray().Concat((await MfaTestKit.JsonAsync(page2)).GetProperty("items").EnumerateArray()).ToList();
        Assert.Equal(2, items.Count);
        Assert.Single(items, static i => i.GetProperty("current").GetBoolean());
        var otherId = items.Single(static i => !i.GetProperty("current").GetBoolean()).GetProperty("id").GetGuid();

        var strangerSession = await Admin.ScalarAsync<Guid>(_kit.Db, """
            SELECT s.id FROM identity.sessions s JOIN identity.users u ON u.id = s.user_id
            WHERE u.normalized_email <> upper($1) AND s.revoked_at IS NULL ORDER BY s.id DESC LIMIT 1
            """, email);
        using (var foreign = await browser.SendAsync(HttpMethod.Delete, $"/me/sessions/{strangerSession}", null))
        {
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        }

        using (var revoked = await browser.SendAsync(HttpMethod.Delete, $"/me/sessions/{otherId}", null))
        {
            Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        }

        using (var gone = await second.SendAsync(HttpMethod.Get, "/auth/session", null, withCsrf: false))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, gone.StatusCode);
        }

        using (var twice = await browser.SendAsync(HttpMethod.Delete, $"/me/sessions/{otherId}", null))
        {
            Assert.Equal(HttpStatusCode.NotFound, twice.StatusCode); // RP-5: a repeat is 404
        }

        var current = items.Single(static i => i.GetProperty("current").GetBoolean()).GetProperty("id").GetGuid();
        var staleCsrf = browser.CsrfToken;
        using (var self = await browser.SendAsync(HttpMethod.Delete, $"/me/sessions/{current}", null))
        {
            Assert.Equal(HttpStatusCode.NoContent, self.StatusCode);
            Assert.Contains("expires=Thu, 01 Jan 1970", MfaTestKit.SetCookie(self, SessionBrowser.SessionCookieName)!, StringComparison.OrdinalIgnoreCase);
        }

        using (var after = await browser.SendAsync(HttpMethod.Get, "/me/sessions", null, withCsrf: false))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        }

        Assert.NotNull(staleCsrf);
        Assert.NotNull(stranger);
    }

    /// <summary>CS-1: the old CSRF token stops working after a principal rotation (enrolment replaces the session).</summary>
    [Fact]
    public async Task CS_1_a_csrf_token_of_the_replaced_session_is_refused()
    {
        var (_, browser) = await _kit.SignedInAsync();
        var (setupId, secret) = await _kit.BeginSetupAsync(browser);
        var staleToken = browser.CsrfToken;
        using (var confirmed = await browser.SendAsync(HttpMethod.Post, "/me/mfa/confirm", new { setupId, code = await _kit.CodeAsync(secret) }))
        {
            Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        }

        using (var stale = await browser.SendAsync(HttpMethod.Post, "/me/step-up", StepUpBody(StepUpActions.MfaDisable)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, stale.StatusCode);
            Assert.Equal("CSRF_INVALID", await MfaTestKit.CodeOfAsync(stale));
        }

        Assert.Equal(staleToken, browser.CsrfToken);
        await browser.RefreshCsrfAsync();
        using var fresh = await browser.SendAsync(HttpMethod.Post, "/me/step-up", StepUpBody(StepUpActions.MfaDisable));
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
    }

    /// <summary>LT-2: a replacement with less than a minute of the original lifetime left is a clean 409, never a 500.</summary>
    [Fact]
    public async Task LT_2_a_replacement_never_extends_and_never_fails_on_a_nearly_expired_session()
    {
        var (email, browser) = await _kit.SignedInAsync();
        var (setupId, secret) = await _kit.BeginSetupAsync(browser);
        await Admin.ExecAsync(_kit.Db, """
            UPDATE identity.sessions s SET expires_at = clock_timestamp() + interval '50 seconds', last_seen_at = clock_timestamp()
            FROM identity.users u WHERE u.id = s.user_id AND u.normalized_email = upper($1) AND s.revoked_at IS NULL
            """, email);
        using var confirmed = await browser.SendAsync(HttpMethod.Post, "/me/mfa/confirm", new { setupId, code = await _kit.CodeAsync(secret) });
        Assert.Equal(HttpStatusCode.Conflict, confirmed.StatusCode);
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_authenticators"));

        // The same rule at disable: a granted, valid session with under 60 seconds left gets 409; nothing changes, the grant stays.
        var enrolled = await _kit.EnrolledAsync();
        using (var granted = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaDisable))
        {
            Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        }

        // Relative to the test clock (its offset grows with every code): 80 seconds now, 50 after the code's step.
        await Admin.ExecAsync(_kit.Db, """
            UPDATE identity.sessions s SET expires_at = $2, last_seen_at = clock_timestamp()
            FROM identity.users u WHERE u.id = s.user_id AND u.normalized_email = upper($1) AND s.revoked_at IS NULL
            """, enrolled.Email, await _kit.NowAsync() + TimeSpan.FromSeconds(80));
        using var disabled = await Disable(enrolled.Browser, await _kit.CodeAsync(enrolled.Secret));
        Assert.Equal(HttpStatusCode.Conflict, disabled.StatusCode);
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.users WHERE two_factor_enabled AND normalized_email = upper($1)", enrolled.Email));
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.step_up_grants WHERE action = 'mfa.disable' AND consumed_at IS NULL"));
    }

    /// <summary>
    /// DP-1a: without a usable ring nothing that needs it works (A8.5, unchanged): no CSRF token can be issued (503), so the
    /// second sign-in step is refused before it runs, and nothing is written.
    /// </summary>
    [Fact]
    public async Task DP_1a_without_a_ready_ring_the_second_step_fails_closed()
    {
        var missing = Path.Combine(Path.GetTempPath(), "docrelay-i04-missing-" + Guid.NewGuid().ToString("N"));
        await using var unready = await _kit.Sessions.StartAsync(new Dictionary<string, string?> { ["Api:DataProtection:KeyDirectory"] = missing });
        var browser = await SessionBrowser.OpenUnreadyAsync(unready);
        using (var csrf = await browser.SendAsync(HttpMethod.Get, "/auth/csrf", null, withCsrf: false))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, csrf.StatusCode);
        }

        using var response = await browser.SendAsync(HttpMethod.Post, "/auth/mfa/verify", new { challengeId = Guid.CreateVersion7(), code = "123456" }, withCsrf: false);
        Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable, response.StatusCode.ToString());
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.sessions"));
    }

    /// <summary>DP-1b: a secret that cannot be unprotected refuses TOTP without counting; recovery codes still work.</summary>
    [Fact]
    public async Task DP_1b_an_unreadable_secret_refuses_totp_uncounted_and_recovery_still_works()
    {
        var enrolled = await _kit.EnrolledAsync();
        var userId = await _kit.UserIdAsync(enrolled.Email);
        var other = await _kit.EnrolledAsync();
        var otherId = await _kit.UserIdAsync(other.Email);
        // A protected secret copied from another account does not unprotect (purpose includes the user id).
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.mfa_authenticators SET protected_secret = (SELECT protected_secret FROM identity.mfa_authenticators WHERE user_id = $2) WHERE user_id = $1",
            userId, otherId);
        var (browser, challenge) = await _kit.ChallengedAsync(enrolled.Email);
        using (var refused = await MfaTestKit.VerifyAsync(browser, challenge, await _kit.CodeAsync(other.Secret)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        Assert.Equal(0L, await BudgetFailuresAsync(enrolled.Email, "totp"));
        using var recovered = await MfaTestKit.VerifyAsync(browser, challenge, enrolled.RecoveryCodes[1]);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
    }

    /// <summary>RP-1..RP-4: a lost reply after an applied commit, then the client's retry.</summary>
    [Fact]
    public async Task RP_repeats_after_a_lost_reply_never_create_a_second_effect()
    {
        // RP-2: confirm applied, reply lost: the retry with the old session is 401; exactly ten codes exist.
        var (email, browser) = await _kit.SignedInAsync();
        var (setupId, secret) = await _kit.BeginSetupAsync(browser);
        var lostReply = browser.On(_kit.Host); // the browser state before the reply
        var code = await _kit.CodeAsync(secret);
        using (var applied = await browser.SendAsync(HttpMethod.Post, "/me/mfa/confirm", new { setupId, code }))
        {
            Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        }

        using (var retry = await lostReply.SendAsync(HttpMethod.Post, "/me/mfa/confirm", new { setupId, code }))
        {
            Assert.True(retry.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, retry.StatusCode.ToString()); // the old session is gone
        }

        Assert.Equal(10L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_recovery_codes"));

        // RP-1: verify applied, reply lost: the retry is 401 (challenge consumed); one new session.
        var (b1, challenge) = await _kit.ChallengedAsync(email);
        var lostVerify = b1.On(_kit.Host);
        var verifyCode = await _kit.CodeAsync(secret);
        var before = await _kit.CountAsync("SELECT count(*) FROM identity.sessions");
        using (var verified = await MfaTestKit.VerifyAsync(b1, challenge, verifyCode))
        {
            Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        }

        using (var verifyRetry = await MfaTestKit.VerifyAsync(lostVerify, challenge, verifyCode))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, verifyRetry.StatusCode);
        }

        Assert.Equal(before + 1, await _kit.CountAsync("SELECT count(*) FROM identity.sessions"));

        // RP-4: a repeated step-up supersedes: one live grant.
        await b1.RefreshCsrfAsync();
        for (var i = 0; i < 2; i++)
        {
            using var granted = await _kit.StepUpAsync(b1, StepUpActions.MfaDisable);
            Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        }

        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.step_up_grants WHERE action = 'mfa.disable' AND consumed_at IS NULL AND superseded_at IS NULL"));

        // RP-3: disable applied, reply lost: the retry with the old session is 401.
        var lostDisable = b1.On(_kit.Host);
        var disableCode = await _kit.CodeAsync(secret);
        using (var disabled = await Disable(b1, disableCode))
        {
            Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        }

        using var disableRetry = await Disable(lostDisable, disableCode);
        Assert.True(disableRetry.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, disableRetry.StatusCode.ToString());
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_authenticators WHERE disabled_at IS NOT NULL"));
    }

    /// <summary>LG-1, LG-2: no secret, code, Key URI, password or email in any captured log; no echo in problem details.</summary>
    [Fact]
    public async Task LG_logs_and_problem_details_never_carry_secrets_codes_or_addresses()
    {
        var enrolled = await _kit.EnrolledAsync();
        var (browser, challenge) = await _kit.ChallengedAsync(enrolled.Email);
        using var bad = await MfaTestKit.VerifyAsync(browser, challenge, "Ab3 _xYz09Qk");
        var problem = await bad.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("Ab3", problem, StringComparison.Ordinal);
        using (var good = await MfaTestKit.VerifyAsync(browser, challenge, enrolled.RecoveryCodes[1])) // a success logs too
        {
            Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        }
        using var wrongStepUp = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaSetup, "sentinel-password-LG", "000000");
        Assert.DoesNotContain("sentinel-password-LG", await wrongStepUp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);

        var texts = _kit.Sessions.Logs.Events.SelectMany(static e => new[] { e.Message, e.Exception?.ToString() ?? "" }.Concat(e.Fields.Values)).ToList();
        var secretB32 = DocRelay.Identity.Domain.Mfa.Base32.Encode(enrolled.Secret);
        foreach (var sentinel in new[] { secretB32, enrolled.RecoveryCodes[0], enrolled.RecoveryCodes[1], "Ab3 _xYz09Qk", enrolled.Email, "sentinel-password-LG", "otpauth://", SessionTestKit.Passphrase })
        {
            Assert.DoesNotContain(texts, t => t.Contains(sentinel, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// FX-1: a fault before the commit at confirm (the replacement), verify (the new session) and disable (the replacement)
    /// gives 500, no cookie and no effect: nothing is enabled or disabled, no challenge, grant, recovery code or TOTP step is
    /// spent, so the very same code succeeds once the fault is gone.
    /// </summary>
    [Fact]
    public async Task FX_1_a_fault_before_commit_changes_nothing()
    {
        var faults = new FaultSwitch();
        await using var faulty = await MfaTestKit.CreateAsync(fixture, nameof(FX_1_a_fault_before_commit_changes_nothing), services =>
        {
            var inner = services.Single(static d => d.ServiceType == typeof(ISessionStore));
            services.Replace(ServiceDescriptor.Scoped<ISessionStore>(sp =>
                new FaultingSessionStore((ISessionStore)ActivatorUtilities.CreateInstance(sp, inner.ImplementationType!), faults)));
        });

        // Confirm.
        var (email, owner) = await faulty.SignedInAsync();
        var (setupId, secret) = await faulty.BeginSetupAsync(owner);
        var setupCode = await faulty.CodeAsync(secret);
        faults.Replace = true;
        using (var failed = await owner.SendAsync(HttpMethod.Post, "/me/mfa/confirm", new { setupId, code = setupCode }))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.Null(MfaTestKit.SetCookie(failed, SessionBrowser.SessionCookieName));
        }

        Assert.Equal(0L, await faulty.CountAsync("SELECT count(*) FROM identity.mfa_authenticators"));
        Assert.Equal(0L, await faulty.CountAsync("SELECT count(*) FROM identity.mfa_recovery_codes"));
        Assert.Equal(0L, await faulty.CountAsync("SELECT count(*) FROM identity.users WHERE two_factor_enabled"));
        faults.Replace = false;
        List<string> codes;
        using (var confirmed = await owner.SendAsync(HttpMethod.Post, "/me/mfa/confirm", new { setupId, code = setupCode }))
        {
            faulty.AssertStatus(HttpStatusCode.OK, confirmed);
            codes = [.. (await MfaTestKit.JsonAsync(confirmed)).GetProperty("codes").EnumerateArray().Select(static c => c.GetString()!)];
        }

        await owner.RefreshCsrfAsync();

        // Verify.
        var (browser, challenge) = await faulty.ChallengedAsync(email);
        faults.Create = true;
        using (var failed = await MfaTestKit.VerifyAsync(browser, challenge, codes[0]))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.Null(MfaTestKit.SetCookie(failed, SessionBrowser.SessionCookieName));
            Assert.Null(MfaTestKit.SetCookie(failed, DocRelay.Identity.Endpoints.Sessions.MfaChallengeCookie.Name));
        }

        Assert.Equal(0L, await faulty.CountAsync("SELECT count(*) FROM identity.mfa_challenges WHERE consumed_at IS NOT NULL"));
        Assert.Equal(0L, await faulty.CountAsync("SELECT count(*) FROM identity.mfa_recovery_codes WHERE used_at IS NOT NULL"));
        Assert.Equal(1L, await faulty.ValidSessionsAsync(email)); // only the owner's
        faults.Create = false;
        using (var verified = await MfaTestKit.VerifyAsync(browser, challenge, codes[0]))
        {
            faulty.AssertStatus(HttpStatusCode.OK, verified);
        }

        // Disable.
        using (var granted = await faulty.StepUpAsync(owner, StepUpActions.MfaDisable))
        {
            Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        }

        var disableCode = await faulty.CodeAsync(secret);
        faults.Replace = true;
        using (var failed = await Disable(owner, disableCode))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.Null(MfaTestKit.SetCookie(failed, SessionBrowser.SessionCookieName));
        }

        Assert.Equal(1L, await faulty.CountAsync("SELECT count(*) FROM identity.users WHERE two_factor_enabled"));
        Assert.Equal(1L, await faulty.CountAsync("SELECT count(*) FROM identity.mfa_authenticators WHERE disabled_at IS NULL"));
        Assert.Equal(1L, await faulty.CountAsync("SELECT count(*) FROM identity.step_up_grants WHERE consumed_at IS NULL AND action = 'mfa.disable'"));
        faults.Replace = false;
        using (var disabled = await Disable(owner, disableCode))
        {
            faulty.AssertStatus(HttpStatusCode.NoContent, disabled);
        }

        Assert.Equal(0L, await faulty.CountAsync("SELECT count(*) FROM identity.users WHERE two_factor_enabled"));
    }

    private sealed class FaultSwitch
    {
        public volatile bool Create;
        public volatile bool Replace;
    }

    /// <summary>Throws after the inner store staged its writes, when switched on: the transaction must roll them back.</summary>
    private sealed class FaultingSessionStore(ISessionStore inner, FaultSwitch faults) : ISessionStore
    {
        public async Task<CreatedSession> CreateAsync(Guid accountId, string securityStamp, bool persistent, Guid? replacedSessionId, CancellationToken cancellationToken)
        {
            var created = await inner.CreateAsync(accountId, securityStamp, persistent, replacedSessionId, cancellationToken);
            return faults.Create ? throw new InvalidOperationException("simulated fault after staging the new session") : created;
        }

        public Task<bool> RevokeAsync(Guid sessionId, DateTimeOffset? revokedAt, CancellationToken cancellationToken) => inner.RevokeAsync(sessionId, revokedAt, cancellationToken);

        public async Task<CreatedSession?> ReplaceAsync(Guid currentSessionId, Guid accountId, string securityStamp, DateTimeOffset now, TimeSpan minimumRemaining,
            CancellationToken cancellationToken)
        {
            var replaced = await inner.ReplaceAsync(currentSessionId, accountId, securityStamp, now, minimumRemaining, cancellationToken);
            return faults.Replace ? throw new InvalidOperationException("simulated fault after staging the replacement session") : replaced;
        }
    }

    private static class MfaLifetimesFor
    {
        public static readonly TimeSpan Challenge = DocRelay.Identity.Application.Mfa.MfaLifetimes.Challenge;
    }
}
