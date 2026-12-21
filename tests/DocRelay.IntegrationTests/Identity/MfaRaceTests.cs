using System.Net;
using DocRelay.Identity.Application.Mfa;
using DocRelay.Identity.Domain.Mfa;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// I04-T03 (design revision 3.1 §8, the T03 rows): races and abuse against the real API, PostgreSQL 17.8 and the runtime
/// roles — replay in parallel (TO-2), parallel verification of one challenge (CH-4), binding mismatches from a challenge-id
/// holder (CH-6), parallel brute force across challenges, step-up and disable (RL-2), concurrent enrolments (CC-1),
/// enrolment against a password-only sign-in (CC-2), a recovery-code verification against disable (CC-3), revocation
/// between authentication and grant consumption (SU-2), parallel step-ups (SU-5), validation after a revocation (SE-2),
/// cookie and session audiences (AU-1), sign-out against an enrolment (I04-T01 review M-1) and the logs of these flows
/// (LG-1). Synchronization is deterministic: a fixture holds the account row (the first lock of every MFA, step-up and
/// session mutation) on its own connection until the requests are queued behind it — never a sleep. PostgreSQL grants
/// queued row locks first come, first served, so "started first" is "locked first". Synthetic data only.
/// </summary>
public sealed class MfaRaceTests(PostgresFixture fixture) : IAsyncLifetime
{
    private MfaTestKit _kit = null!;
    private int _peer;

    // Debug included: the refusal paths log at Debug (design §5.14), and LG-1 must see them.
    public async ValueTask InitializeAsync() => _kit = await MfaTestKit.CreateAsync(fixture, nameof(MfaRaceTests),
        settings: new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = "Debug" });

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A browser with its own client address (its own rate-limit partition), never shared by chance.</summary>
    private Task<SessionBrowser> BrowserAsync(TestApiHost? host = null) =>
        SessionBrowser.OpenAsync(host ?? _kit.Host, $"198.51.100.{Interlocked.Increment(ref _peer) % 250 + 1}");

    private Task<HttpResponseMessage> Disable(SessionBrowser browser, string code) => browser.SendAsync(HttpMethod.Post, "/me/mfa/disable", new { code });

    private Task<HttpResponseMessage> Confirm(SessionBrowser browser, Guid setupId, string code) =>
        browser.SendAsync(HttpMethod.Post, "/me/mfa/confirm", new { setupId, code });

    private async Task<HttpStatusCode> StateOfAsync(SessionBrowser browser)
    {
        using var state = await browser.SendAsync(HttpMethod.Get, "/auth/session", null, withCsrf: false);
        return state.StatusCode;
    }

    private Task<Guid> CurrentSessionAsync(Guid userId) => Admin.ScalarAsync<Guid>(_kit.Db,
        "SELECT id FROM identity.sessions WHERE user_id = $1 AND revoked_at IS NULL ORDER BY id DESC LIMIT 1", userId);

    /// <summary>Holds the account row (FOR UPDATE) on a separate connection until disposed (rolled back).</summary>
    private sealed class AccountHold(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        private bool _released;

        public async ValueTask DisposeAsync()
        {
            await ReleaseAsync(); // also when an assertion failed before the release
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }

        public async Task ReleaseAsync()
        {
            if (_released)
            {
                return;
            }

            _released = true;
            await transaction.RollbackAsync(CancellationToken.None);
        }
    }

    private async Task<AccountHold> HoldAsync(Guid userId)
    {
        var connection = new NpgsqlConnection(_kit.Db.AdminConnectionString);
        try
        {
            await connection.OpenAsync(Ct);
            var transaction = await connection.BeginTransactionAsync(Ct);
            await using (var command = new NpgsqlCommand("SELECT 1 FROM identity.users WHERE id = $1 FOR UPDATE", connection, transaction))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = userId });
                await command.ExecuteNonQueryAsync(Ct);
            }

            return new AccountHold(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Revokes a session in an open transaction (its row stays locked) until committed or disposed.</summary>
    private async Task<(NpgsqlConnection Connection, NpgsqlTransaction Transaction)> RevokeUncommittedAsync(Guid sessionId)
    {
        var connection = new NpgsqlConnection(_kit.Db.AdminConnectionString);
        try
        {
            await connection.OpenAsync(Ct);
            var transaction = await connection.BeginTransactionAsync(Ct);
            await using (var command = new NpgsqlCommand("UPDATE identity.sessions SET revoked_at = clock_timestamp() WHERE id = $1", connection, transaction))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = sessionId });
                Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
            }

            return (connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Waits until at least <paramref name="count"/> control-plane backends of this test's database wait for a row lock (a
    /// tuple lock or the holding transaction) — the only lock waits these flows have.
    /// </summary>
    private async Task WaitForWaitersAsync(int count)
    {
        for (var attempt = 0; attempt < 800; attempt++)
        {
            var waiting = await Admin.ScalarAsync<long>(_kit.Db, """
                SELECT count(*) FROM pg_stat_activity
                WHERE datname = current_database() AND usename = 'docrelay_control' AND wait_event_type = 'Lock'
                  AND wait_event IN ('tuple', 'transactionid')
                """);
            if (waiting >= count)
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        throw new TimeoutException($"Fewer than {count} requests ever waited for the account lock.\n{_kit.Errors()}");
    }

    /// <summary>Waits until a control-plane backend is blocked by the given backend (pg_blocking_pids), i.e. on its row lock.</summary>
    private async Task WaitForBlockedByAsync(int blockerPid)
    {
        for (var attempt = 0; attempt < 800; attempt++)
        {
            var blocked = await Admin.ScalarAsync<long>(_kit.Db, """
                SELECT count(*) FROM pg_stat_activity
                WHERE datname = current_database() AND usename = 'docrelay_control' AND $1 = ANY (pg_blocking_pids(pid))
                """, blockerPid);
            if (blocked > 0)
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        throw new TimeoutException($"No request was ever blocked by the fixture's session-row lock.\n{_kit.Errors()}");
    }

    /// <summary>LG-1: no secret, code, address or password of these flows in any captured log record.</summary>
    private void AssertNothingSecretLogged(MfaTestKit.Enrolled enrolled, params string?[] more)
    {
        var events = _kit.Sessions.Logs.Events.ToList();
        Assert.Contains(events, static e => e.Level == Microsoft.Extensions.Logging.LogLevel.Debug); // Debug was captured too
        var texts = events.SelectMany(static e => new[] { e.Message, e.Exception?.ToString() ?? "" }.Concat(e.Fields.Values)).ToList();
        Assert.NotEmpty(texts); // the capture saw these flows (no vacuous pass)
        var sentinels = new[] { Base32.Encode(enrolled.Secret), enrolled.Email, SessionTestKit.Passphrase, "otpauth://", enrolled.Browser.SessionCookie }
            .Concat(enrolled.RecoveryCodes).Concat(more).OfType<string>().Where(static v => v.Length >= 6).ToList();
        // A boolean, so that a failure never prints the captured records (they would carry the sentinel).
        Assert.False(sentinels.Any(sentinel => texts.Any(t => t.Contains(sentinel, StringComparison.OrdinalIgnoreCase))), "a secret, code, address or password was logged");
    }

    /// <summary>TO-2: one TOTP code sent twice in parallel (two challenges of one account) takes effect once.</summary>
    [Fact]
    public async Task TO_2_the_same_code_in_parallel_has_one_effect()
    {
        var enrolled = await _kit.EnrolledAsync();
        var (first, a) = await _kit.ChallengedAsync(enrolled.Email, browser: await BrowserAsync());
        var (second, b) = await _kit.ChallengedAsync(enrolled.Email, browser: await BrowserAsync());
        var code = await _kit.CodeAsync(enrolled.Secret);

        HttpResponseMessage[] answers;
        await using (var hold = await HoldAsync(await _kit.UserIdAsync(enrolled.Email)))
        {
            var racing = new[] { MfaTestKit.VerifyAsync(first, a, code), MfaTestKit.VerifyAsync(second, b, code) };
            await WaitForWaitersAsync(2);
            await hold.ReleaseAsync();
            answers = await Task.WhenAll(racing);
        }

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Unauthorized], answers.Select(static r => r.StatusCode).Order());
        Assert.Equal(2L, await _kit.ValidSessionsAsync(enrolled.Email)); // the enrolled browser's and exactly one new one
        // The loser's replayed (valid) code counts as one TOTP failure (design §5.8: a replay is a failure).
        Assert.Equal(1L, await _kit.CountAsync("SELECT failures::bigint FROM identity.mfa_failure_budgets WHERE factor = 'totp'"));
        var challengeCookie = DocRelay.Identity.Endpoints.Sessions.MfaChallengeCookie.Name;
        AssertNothingSecretLogged(enrolled, code, first.Cookies.GetValueOrDefault(challengeCookie), second.Cookies.GetValueOrDefault(challengeCookie),
            first.SessionCookie, second.SessionCookie);
    }

    /// <summary>CH-4: two valid factors for one challenge in parallel give one session; the loser spends nothing.</summary>
    [Fact]
    public async Task CH_4_two_parallel_verifications_of_one_challenge_give_one_session()
    {
        var enrolled = await _kit.EnrolledAsync();
        var (browser, challenge) = await _kit.ChallengedAsync(enrolled.Email, browser: await BrowserAsync());
        var twin = browser.On(_kit.Host); // the same challenge cookie, its own cookie jar
        var code = await _kit.CodeAsync(enrolled.Secret);

        HttpResponseMessage totp, recovery;
        await using (var hold = await HoldAsync(await _kit.UserIdAsync(enrolled.Email)))
        {
            var byTotp = MfaTestKit.VerifyAsync(browser, challenge, code);
            var byRecovery = MfaTestKit.VerifyAsync(twin, challenge, enrolled.RecoveryCodes[0]);
            await WaitForWaitersAsync(2);
            await hold.ReleaseAsync();
            (totp, recovery) = (await byTotp, await byRecovery);
        }

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Unauthorized], new[] { totp.StatusCode, recovery.StatusCode }.Order());
        Assert.Equal(2L, await _kit.ValidSessionsAsync(enrolled.Email));
        var usedCodes = await _kit.CountAsync("SELECT count(*) FROM identity.mfa_recovery_codes WHERE used_at IS NOT NULL");
        Assert.Equal(recovery.StatusCode == HttpStatusCode.OK ? 1L : 0L, usedCodes); // the refused one burnt nothing
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_failure_budgets")); // and counted nothing
    }

    /// <summary>
    /// CH-6: a holder of the challenge id with another challenge's cookie (its own account's: a binding that exists but does
    /// not match) gets only its own per-client 429; the challenge and the account budget never see a mismatch, a request
    /// without any cookie is refused the same way, and the owner's verification still works.
    /// </summary>
    [Fact]
    public async Task CH_6_binding_mismatches_are_limited_per_client_and_never_reach_the_challenge()
    {
        var enrolled = await _kit.EnrolledAsync();
        var (owner, challenge) = await _kit.ChallengedAsync(enrolled.Email, browser: await BrowserAsync());
        var accomplice = await _kit.EnrolledAsync();
        var (attacker, _) = await _kit.ChallengedAsync(accomplice.Email, browser: await BrowserAsync()); // a real, foreign binding
        using (var cookieless = await MfaTestKit.VerifyAsync(await BrowserAsync(), challenge, "123456"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, cookieless.StatusCode);
        }

        for (var attempt = 0; attempt < 20; attempt++)
        {
            using var refused = await MfaTestKit.VerifyAsync(attacker, challenge, "123456");
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        using (var limited = await MfaTestKit.VerifyAsync(attacker, challenge, "123456"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.True(limited.Headers.RetryAfter is not null);
        }

        Assert.Equal(0L, await _kit.CountAsync("SELECT coalesce(sum(failed_attempts), 0)::bigint FROM identity.mfa_challenges"));
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_failure_budgets"));
        using var verified = await MfaTestKit.VerifyAsync(owner, challenge, await _kit.CodeAsync(enrolled.Secret));
        _kit.AssertStatus(HttpStatusCode.OK, verified);
    }

    /// <summary>CC-1: two sessions confirm their own setups; the first to lock the account wins, the other gets 409.</summary>
    [Fact]
    public async Task CC_1_concurrent_enrolments_store_exactly_one_authenticator()
    {
        var (email, first) = await _kit.SignedInAsync();
        var second = await BrowserAsync();
        using (var signedIn = await second.SignInAsync(email))
        {
            Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        }

        await second.RefreshCsrfAsync();
        var (setupA, secretA) = await _kit.BeginSetupAsync(first);
        var (setupB, secretB) = await _kit.BeginSetupAsync(second);
        var codeA = await _kit.CodeAsync(secretA);
        var codeB = await _kit.CurrentCodeAsync(secretB);
        var userId = await _kit.UserIdAsync(email);

        HttpResponseMessage a, b;
        await using (var hold = await HoldAsync(userId))
        {
            var confirmA = Confirm(first, setupA, codeA);
            await WaitForWaitersAsync(1);
            var confirmB = Confirm(second, setupB, codeB);
            await WaitForWaitersAsync(2);
            await hold.ReleaseAsync();
            (a, b) = (await confirmA, await confirmB);
        }

        _kit.AssertStatus(HttpStatusCode.OK, a);
        Assert.Equal(HttpStatusCode.Conflict, b.StatusCode);
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_authenticators WHERE user_id = $1 AND disabled_at IS NULL", userId));
        Assert.Equal(10L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_recovery_codes WHERE user_id = $1 AND revoked_at IS NULL", userId));
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_setups WHERE user_id = $1 AND consumed_at IS NOT NULL", userId));
        Assert.Equal(1L, await _kit.ValidSessionsAsync(email)); // the winner's replacement; the other session was revoked
        Assert.Equal(HttpStatusCode.Unauthorized, await StateOfAsync(second));
    }

    /// <summary>
    /// CC-2: a password-only sign-in that read the credential before an enrolment committed never yields a usable
    /// session — whether it locks the account after the enrolment (it gets a challenge bound to the old stamp, which no
    /// code completes) or before it (its session is revoked by the enrolment and refused on first use).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CC_2_a_sign_in_racing_an_enrolment_never_keeps_a_password_only_session(bool enrolmentFirst)
    {
        var (email, owner) = await _kit.SignedInAsync();
        var (setupId, secret) = await _kit.BeginSetupAsync(owner);
        var code = await _kit.CodeAsync(secret);
        var other = await BrowserAsync();

        HttpResponseMessage confirmed, signedIn;
        await using (var hold = await HoldAsync(await _kit.UserIdAsync(email)))
        {
            Task<HttpResponseMessage> confirm, signIn;
            if (enrolmentFirst)
            {
                confirm = Confirm(owner, setupId, code);
                await WaitForWaitersAsync(1);
                signIn = other.SignInAsync(email); // reads the credential (the old stamp), then queues for the lock
                await WaitForWaitersAsync(2);
            }
            else
            {
                signIn = other.SignInAsync(email);
                await WaitForWaitersAsync(1);
                confirm = Confirm(owner, setupId, code);
                await WaitForWaitersAsync(2);
            }

            await hold.ReleaseAsync();
            (confirmed, signedIn) = (await confirm, await signIn);
        }

        _kit.AssertStatus(HttpStatusCode.OK, confirmed);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        var answer = await MfaTestKit.JsonAsync(signedIn);
        var state = answer.GetProperty("state").GetString();
        if (enrolmentFirst)
        {
            Assert.Equal("mfa_required", state);
            var challenge = answer.GetProperty("challengeId").GetGuid();
            await other.RefreshCsrfAsync();
            using var verified = await MfaTestKit.VerifyAsync(other, challenge, await _kit.CodeAsync(secret));
            Assert.Equal(HttpStatusCode.Unauthorized, verified.StatusCode); // bound to the stamp the enrolment rotated
        }
        else
        {
            Assert.Equal("authenticated", state);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await StateOfAsync(other)); // no usable session either way
        Assert.Equal(1L, await _kit.ValidSessionsAsync(email)); // only the enrolling browser's replacement
    }

    /// <summary>CC-3: a recovery-code verification racing disable, in both orders, leaves no valid session from the verify.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CC_3_a_recovery_verification_racing_disable_leaves_no_session(bool verifyFirst)
    {
        var enrolled = await _kit.EnrolledAsync();
        using (var granted = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaDisable))
        {
            _kit.AssertStatus(HttpStatusCode.OK, granted);
        }

        var (device, challenge) = await _kit.ChallengedAsync(enrolled.Email, browser: await BrowserAsync());

        HttpResponseMessage verified, disabled;
        await using (var hold = await HoldAsync(await _kit.UserIdAsync(enrolled.Email)))
        {
            Task<HttpResponseMessage> verify, disable;
            if (verifyFirst)
            {
                verify = MfaTestKit.VerifyAsync(device, challenge, enrolled.RecoveryCodes[0]);
                await WaitForWaitersAsync(1);
                disable = Disable(enrolled.Browser, enrolled.RecoveryCodes[1]);
            }
            else
            {
                disable = Disable(enrolled.Browser, enrolled.RecoveryCodes[1]);
                await WaitForWaitersAsync(1);
                verify = MfaTestKit.VerifyAsync(device, challenge, enrolled.RecoveryCodes[0]);
            }

            await WaitForWaitersAsync(2);
            await hold.ReleaseAsync();
            (verified, disabled) = (await verify, await disable);
        }

        _kit.AssertStatus(HttpStatusCode.NoContent, disabled);
        Assert.Equal(verifyFirst ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, verified.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await StateOfAsync(device)); // revoked by disable, or never created
        Assert.Equal(1L, await _kit.ValidSessionsAsync(enrolled.Email)); // the disabling browser's replacement only
        AssertNothingSecretLogged(enrolled);
    }

    /// <summary>SU-2: the session is revoked after the request was authenticated and before the grant is consumed: 403.</summary>
    [Fact]
    public async Task SU_2_a_grant_of_a_session_revoked_in_between_is_not_consumed()
    {
        var (email, browser) = await _kit.SignedInAsync();
        using (var granted = await _kit.StepUpAsync(browser, StepUpActions.MfaSetup))
        {
            _kit.AssertStatus(HttpStatusCode.OK, granted);
        }

        var userId = await _kit.UserIdAsync(email);
        var session = await CurrentSessionAsync(userId);
        HttpResponseMessage setup;
        await using (var hold = await HoldAsync(userId))
        {
            var pending = browser.SendAsync(HttpMethod.Post, "/me/mfa/setup", null);
            await WaitForWaitersAsync(1); // authenticated; the handler waits for the account lock
            await Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET revoked_at = clock_timestamp() WHERE id = $1", session);
            await hold.ReleaseAsync();
            setup = await pending;
        }

        Assert.Equal(HttpStatusCode.Forbidden, setup.StatusCode);
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_setups WHERE user_id = $1", userId));
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.step_up_grants WHERE user_id = $1 AND consumed_at IS NOT NULL", userId));
    }

    /// <summary>SU-5: two parallel step-ups for one session and action: no 500, exactly one live grant.</summary>
    [Fact]
    public async Task SU_5_parallel_step_ups_leave_one_live_grant()
    {
        var (email, browser) = await _kit.SignedInAsync();
        var userId = await _kit.UserIdAsync(email);
        HttpResponseMessage[] answers;
        await using (var hold = await HoldAsync(userId))
        {
            var racing = new[] { _kit.StepUpAsync(browser.On(_kit.Host), StepUpActions.MfaSetup), _kit.StepUpAsync(browser.On(_kit.Host), StepUpActions.MfaSetup) };
            await WaitForWaitersAsync(2);
            await hold.ReleaseAsync();
            answers = await Task.WhenAll(racing);
        }

        Assert.All(answers, a => _kit.AssertStatus(HttpStatusCode.OK, a));
        Assert.Equal(1L, await _kit.CountAsync(
            "SELECT count(*) FROM identity.step_up_grants WHERE user_id = $1 AND action = 'mfa.setup' AND consumed_at IS NULL AND superseded_at IS NULL", userId));
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.step_up_grants WHERE user_id = $1 AND superseded_at IS NOT NULL", userId));
    }

    /// <summary>SE-2: once a revocation committed, the next request of that session is refused (no cached validation).</summary>
    [Fact]
    public async Task SE_2_a_request_after_the_revocation_commit_is_refused()
    {
        var (email, mine) = await _kit.SignedInAsync();
        var other = await BrowserAsync();
        using (var signedIn = await other.SignInAsync(email))
        {
            Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, await StateOfAsync(other)); // validated once (a cache would keep it valid)
        var otherSession = await CurrentSessionAsync(await _kit.UserIdAsync(email));
        using (var revoked = await mine.SendAsync(HttpMethod.Delete, $"/me/sessions/{otherSession}", null))
        {
            _kit.AssertStatus(HttpStatusCode.NoContent, revoked);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await StateOfAsync(other));
        Assert.Equal(HttpStatusCode.OK, await StateOfAsync(mine));
    }

    /// <summary>
    /// AU-1: only business sessions exist and validate (the database refuses any other audience); the challenge cookie is
    /// not a session, and a session cookie is not a challenge binding (refused, nothing counted on the challenge).
    /// </summary>
    [Fact]
    public async Task AU_1_cookies_and_sessions_keep_their_audiences()
    {
        var enrolled = await _kit.EnrolledAsync();
        var userId = await _kit.UserIdAsync(enrolled.Email);
        var session = await CurrentSessionAsync(userId);
        var refused = await Assert.ThrowsAsync<PostgresException>(() => Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET audience = 'platform' WHERE id = $1", session));
        Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);

        var (holder, challenge) = await _kit.ChallengedAsync(enrolled.Email, browser: await BrowserAsync());
        var challengeCookie = holder.Cookies[DocRelay.Identity.Endpoints.Sessions.MfaChallengeCookie.Name];
        var impostor = await BrowserAsync();
        impostor.SetCookie(SessionBrowser.SessionCookieName, challengeCookie);
        Assert.Equal(HttpStatusCode.Unauthorized, await StateOfAsync(impostor));

        var swapped = await BrowserAsync();
        swapped.SetCookie(DocRelay.Identity.Endpoints.Sessions.MfaChallengeCookie.Name, enrolled.Browser.SessionCookie);
        using (var verify = await MfaTestKit.VerifyAsync(swapped, challenge, await _kit.CodeAsync(enrolled.Secret)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, verify.StatusCode);
        }

        Assert.Equal(0L, await _kit.CountAsync("SELECT failed_attempts::bigint FROM identity.mfa_challenges WHERE id = $1", challenge));
        Assert.Equal(1L, await _kit.ValidSessionsAsync(enrolled.Email));
        AssertNothingSecretLogged(enrolled, challengeCookie);
    }

    /// <summary>A sign-out that commits while an enrolment still waits for the account lock mints no session (refused early).</summary>
    [Fact]
    public async Task M1_a_sign_out_during_an_enrolment_leaves_no_session()
    {
        var (email, browser) = await _kit.SignedInAsync();
        var (setupId, secret) = await _kit.BeginSetupAsync(browser);
        var code = await _kit.CodeAsync(secret);
        var userId = await _kit.UserIdAsync(email);

        HttpResponseMessage confirmed;
        await using (var hold = await HoldAsync(userId))
        {
            var confirm = Confirm(browser, setupId, code);
            await WaitForWaitersAsync(1); // authenticated; waiting for the account lock
            using (var signedOut = await browser.On(_kit.Host).SendAsync(HttpMethod.Delete, "/auth/session", null))
            {
                Assert.Equal(HttpStatusCode.NoContent, signedOut.StatusCode); // sign-out takes no account lock
            }

            await hold.ReleaseAsync();
            confirmed = await confirm;
        }

        Assert.Equal(HttpStatusCode.Conflict, confirmed.StatusCode);
        Assert.Null(MfaTestKit.SetCookie(confirmed, SessionBrowser.SessionCookieName));
        Assert.Equal(0L, await _kit.ValidSessionsAsync(email));
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_authenticators WHERE user_id = $1", userId));
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.users WHERE id = $1 AND two_factor_enabled", userId));
    }

    /// <summary>
    /// I04-T01 review M-1, the exact window: a sign-out commits after the confirmation's replacement read the session and
    /// before its revoking update (the fixture holds the session row, so the update waits for it). The replacement
    /// revokes nothing, so it mints nothing: 409, nothing enabled, no session.
    /// </summary>
    [Fact]
    public async Task M1_a_sign_out_committing_inside_the_replacement_mints_no_session()
    {
        var (email, browser) = await _kit.SignedInAsync();
        var (setupId, secret) = await _kit.BeginSetupAsync(browser);
        var code = await _kit.CodeAsync(secret);
        var userId = await _kit.UserIdAsync(email);
        var session = await CurrentSessionAsync(userId);

        HttpResponseMessage confirmed;
        var (connection, revoke) = (default(NpgsqlConnection), default(NpgsqlTransaction));
        try
        {
            await using (var hold = await HoldAsync(userId))
            {
                var confirm = Confirm(browser, setupId, code);
                await WaitForWaitersAsync(1); // authenticated; at the account lock
                (connection, revoke) = await RevokeUncommittedAsync(session); // the sign-out, not yet committed
                await hold.ReleaseAsync();
                await WaitForBlockedByAsync(connection.ProcessID); // every read passed; the replacement's update waits
                await revoke.CommitAsync(Ct);
                confirmed = await confirm;
            }
        }
        finally
        {
            if (revoke is not null) await revoke.DisposeAsync();
            if (connection is not null) await connection.DisposeAsync();
        }

        Assert.Equal(HttpStatusCode.Conflict, confirmed.StatusCode);
        Assert.Null(MfaTestKit.SetCookie(confirmed, SessionBrowser.SessionCookieName));
        Assert.Equal(0L, await _kit.ValidSessionsAsync(email));
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_authenticators WHERE user_id = $1", userId));
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.users WHERE id = $1 AND two_factor_enabled", userId));
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_setups WHERE id = $1 AND consumed_at IS NOT NULL", setupId));
    }

    /// <summary>A second, MFA-verified session of the enrolled account on another device (S2).</summary>
    private async Task<SessionBrowser> SecondDeviceAsync(MfaTestKit.Enrolled enrolled)
    {
        var (device, challenge) = await _kit.ChallengedAsync(enrolled.Email, browser: await BrowserAsync());
        using (var verified = await MfaTestKit.VerifyAsync(device, challenge, await _kit.CodeAsync(enrolled.Secret)))
        {
            _kit.AssertStatus(HttpStatusCode.OK, verified);
        }

        return device;
    }

    private Task<string> DisableStateAsync(Guid userId) => Admin.ScalarAsync<string>(_kit.Db, """
        SELECT u.security_stamp || '|' || u.two_factor_enabled
            || '|' || (SELECT count(*) FROM identity.mfa_recovery_codes c WHERE c.user_id = u.id AND c.used_at IS NULL AND c.revoked_at IS NULL)
            || '|' || (SELECT count(*) FROM identity.step_up_grants g WHERE g.user_id = u.id AND g.action = 'mfa.disable' AND g.consumed_at IS NULL)
            || '|' || (SELECT a.last_used_step || '/' || (a.disabled_at IS NULL) FROM identity.mfa_authenticators a WHERE a.user_id = u.id)
            || '|' || (SELECT coalesce(string_agg(b.factor || b.failures, ','), '') FROM identity.mfa_failure_budgets b WHERE b.user_id = u.id)
        FROM identity.users u WHERE u.id = $1
        """, userId);

    /// <summary>
    /// I04-SEC-01 DS-1/DS-2/DS-2T: the disable lost its race against a revocation of its session — 409 STATE_CONFLICT,
    /// no cookie, and the whole transaction rolled back: stamp, flag, codes, grant, authenticator and budgets exactly as
    /// before, the other device's session S2 still valid, the presented session S1 revoked (the revoker won).
    /// </summary>
    private async Task AssertDisableLostAsync(HttpResponseMessage disabled, Guid userId, string before, SessionBrowser secondDevice, Guid s1)
    {
        _kit.AssertStatus(HttpStatusCode.Conflict, disabled);
        Assert.Equal("STATE_CONFLICT", await MfaTestKit.CodeOfAsync(disabled));
        Assert.Null(MfaTestKit.SetCookie(disabled, SessionBrowser.SessionCookieName));
        Assert.Equal(before, await DisableStateAsync(userId));
        Assert.Equal(HttpStatusCode.OK, await StateOfAsync(secondDevice)); // RevokeOtherSessions was rolled back
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.sessions WHERE id = $1 AND revoked_at IS NOT NULL", s1));
    }

    /// <summary>
    /// DS-1 (W2; the T03 M1 disable test, tightened by I04-SEC-01): a revocation commits while the replacement's revoking
    /// update waits for the session row. The disable answers 409 and changes nothing (it answered 500 before).
    /// </summary>
    [Fact]
    public async Task DS_1_a_sign_out_committing_inside_the_disable_replacement_is_a_409_and_changes_nothing()
    {
        var enrolled = await _kit.EnrolledAsync();
        var secondDevice = await SecondDeviceAsync(enrolled);
        using (var granted = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaDisable))
        {
            _kit.AssertStatus(HttpStatusCode.OK, granted);
        }

        var userId = await _kit.UserIdAsync(enrolled.Email);
        var session = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT session_id FROM identity.step_up_grants WHERE user_id = $1 AND action = 'mfa.disable'", userId);
        var before = await DisableStateAsync(userId);
        HttpResponseMessage disabled;
        var (connection, revoke) = (default(NpgsqlConnection), default(NpgsqlTransaction));
        try
        {
            await using (var hold = await HoldAsync(userId))
            {
                var disable = Disable(enrolled.Browser, enrolled.RecoveryCodes[0]);
                await WaitForWaitersAsync(1);
                (connection, revoke) = await RevokeUncommittedAsync(session);
                await hold.ReleaseAsync();
                await WaitForBlockedByAsync(connection.ProcessID);
                await revoke.CommitAsync(Ct);
                disabled = await disable;
            }
        }
        finally
        {
            if (revoke is not null) await revoke.DisposeAsync();
            if (connection is not null) await connection.DisposeAsync();
        }

        await AssertDisableLostAsync(disabled, userId, before, secondDevice, session);
    }

    /// <summary>Holds rows FOR UPDATE on an admin connection (any table, by a filter on user_id) until disposed.</summary>
    private async Task<AccountHold> HoldRowsAsync(string sql, Guid userId)
    {
        var connection = new NpgsqlConnection(_kit.Db.AdminConnectionString);
        try
        {
            await connection.OpenAsync(Ct);
            var transaction = await connection.BeginTransactionAsync(Ct);
            await using (var command = new NpgsqlCommand(sql, connection, transaction))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = userId });
                Assert.True(await command.ExecuteNonQueryAsync(Ct) != 0, "the fixture held no row");
            }

            _heldPid = connection.ProcessID;
            return new AccountHold(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private int _heldPid;

    /// <summary>
    /// W1 at disable: the factor's write waits at a fixture-held row (after the session checks); a real sign-out of the
    /// presented session commits meanwhile; on release the grant consumption finds no valid session.
    /// </summary>
    private async Task<HttpResponseMessage> DisableAcrossSignOutAsync(MfaTestKit.Enrolled enrolled, string heldRows, string code)
    {
        var userId = await _kit.UserIdAsync(enrolled.Email);
        HttpResponseMessage disabled;
        await using (var held = await HoldRowsAsync(heldRows, userId))
        {
            var disable = Disable(enrolled.Browser, code);
            await WaitForBlockedByAsync(_heldPid);
            using (var signedOut = await enrolled.Browser.On(_kit.Host).SendAsync(HttpMethod.Delete, "/auth/session", null))
            {
                _kit.AssertStatus(HttpStatusCode.NoContent, signedOut);
            }

            await held.ReleaseAsync();
            disabled = await disable;
        }

        return disabled;
    }

    /// <summary>DS-2 (W1, recovery code): the code's use waits; the sign-out commits; 409 and nothing changes.</summary>
    [Fact]
    public async Task DS_2_a_sign_out_before_the_grant_consumption_is_a_409_and_the_recovery_code_is_not_burnt()
    {
        var enrolled = await _kit.EnrolledAsync();
        var secondDevice = await SecondDeviceAsync(enrolled);
        using (var granted = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaDisable))
        {
            _kit.AssertStatus(HttpStatusCode.OK, granted);
        }

        var userId = await _kit.UserIdAsync(enrolled.Email);
        var session = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT session_id FROM identity.step_up_grants WHERE user_id = $1 AND action = 'mfa.disable'", userId);
        var before = await DisableStateAsync(userId);
        var disabled = await DisableAcrossSignOutAsync(enrolled,
            "SELECT 1 FROM identity.mfa_recovery_codes WHERE user_id = $1 FOR UPDATE", enrolled.RecoveryCodes[0]);
        await AssertDisableLostAsync(disabled, userId, before, secondDevice, session);
    }

    /// <summary>DS-2T (W1, TOTP): the step advance waits; the sign-out commits; 409 and the step is not burnt.</summary>
    [Fact]
    public async Task DS_2T_a_sign_out_before_the_grant_consumption_is_a_409_and_the_totp_step_is_not_burnt()
    {
        var enrolled = await _kit.EnrolledAsync();
        var secondDevice = await SecondDeviceAsync(enrolled);
        using (var granted = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaDisable))
        {
            _kit.AssertStatus(HttpStatusCode.OK, granted);
        }

        var userId = await _kit.UserIdAsync(enrolled.Email);
        var session = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT session_id FROM identity.step_up_grants WHERE user_id = $1 AND action = 'mfa.disable'", userId);
        var code = await _kit.CodeAsync(enrolled.Secret);
        var before = await DisableStateAsync(userId); // includes last_used_step
        var disabled = await DisableAcrossSignOutAsync(enrolled, "SELECT 1 FROM identity.mfa_authenticators WHERE user_id = $1 FOR UPDATE", code);
        await AssertDisableLostAsync(disabled, userId, before, secondDevice, session);

        // The step was not burnt: the same code still signs in once (and only once).
        var (device, challenge) = await _kit.ChallengedAsync(enrolled.Email, browser: await BrowserAsync());
        using var verified = await MfaTestKit.VerifyAsync(device, challenge, code);
        _kit.AssertStatus(HttpStatusCode.OK, verified);
    }

    /// <summary>
    /// DS-3: failure accounting under the same race — a wrong code waits at its failure write (one earlier failure exists);
    /// the sign-out commits; the 422 still commits exactly one more failure, and nothing else changes.
    /// </summary>
    [Fact]
    public async Task DS_3_a_wrong_code_racing_a_sign_out_still_commits_its_failure()
    {
        var enrolled = await _kit.EnrolledAsync();
        using (var granted = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaDisable))
        {
            _kit.AssertStatus(HttpStatusCode.OK, granted);
        }

        var userId = await _kit.UserIdAsync(enrolled.Email);
        var now = await _kit.NowAsync();
        var wrong = Totp.Code(enrolled.Secret, Totp.StepAt(now) + 1_000);
        using (var first = await Disable(enrolled.Browser, wrong))
        {
            _kit.AssertStatus(HttpStatusCode.UnprocessableEntity, first);
        }

        Assert.Equal(1L, await _kit.CountAsync("SELECT failures::bigint FROM identity.mfa_failure_budgets WHERE user_id = $1 AND factor = 'totp'", userId));
        var disabled = await DisableAcrossSignOutAsync(enrolled, "SELECT 1 FROM identity.mfa_failure_budgets WHERE user_id = $1 FOR UPDATE", wrong);

        _kit.AssertStatus(HttpStatusCode.UnprocessableEntity, disabled);
        Assert.Equal(2L, await _kit.CountAsync("SELECT failures::bigint FROM identity.mfa_failure_budgets WHERE user_id = $1 AND factor = 'totp'", userId));
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.step_up_grants WHERE user_id = $1 AND action = 'mfa.disable' AND consumed_at IS NULL", userId));
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.users WHERE id = $1 AND two_factor_enabled", userId));
    }

    /// <summary>
    /// DS-4: a revoker other than sign-out — another tab of the same browser signs in as account C, which rotates (revokes)
    /// the presented session S1 under C's lock while disable(S1) waits at its replacement. The rotation is queued first on
    /// S1's row (FIFO), so the disable's revoking update finds S1 revoked: 409, nothing changes; C's sign-in succeeds.
    /// </summary>
    [Fact]
    public async Task DS_4_a_sign_in_as_another_account_rotating_the_session_makes_disable_a_409()
    {
        var enrolled = await _kit.EnrolledAsync();
        var secondDevice = await SecondDeviceAsync(enrolled);
        var emailC = await _kit.Sessions.ActivatedAccountAsync(_kit.Host);
        using (var granted = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaDisable))
        {
            _kit.AssertStatus(HttpStatusCode.OK, granted);
        }

        var userId = await _kit.UserIdAsync(enrolled.Email);
        var session = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT session_id FROM identity.step_up_grants WHERE user_id = $1 AND action = 'mfa.disable'", userId);
        var before = await DisableStateAsync(userId);
        HttpResponseMessage disabled;
        HttpResponseMessage signedInAsC;
        await using (var account = await HoldAsync(userId))
        {
            var disable = Disable(enrolled.Browser, enrolled.RecoveryCodes[0]);
            await WaitForWaitersAsync(1);
            await using (var row = await HoldRowsAsync("SELECT 1 FROM identity.sessions WHERE id = $1 FOR UPDATE", session))
            {
                var otherTab = enrolled.Browser.On(_kit.Host);
                var signIn = otherTab.SignInAsync(emailC); // presents S1: its rotation revokes S1 (queued first on S1's row)
                await WaitForSessionUpdatesWaitingAsync(1);
                await account.ReleaseAsync();
                await WaitForSessionUpdatesWaitingAsync(2); // the disable's replacement now waits behind the rotation
                await row.ReleaseAsync();
                signedInAsC = await signIn;
                disabled = await disable;
            }
        }

        _kit.AssertStatus(HttpStatusCode.OK, signedInAsC);
        await AssertDisableLostAsync(disabled, userId, before, secondDevice, session);
    }

    /// <summary>
    /// Waits until at least <paramref name="count"/> control-plane updates of identity.sessions wait for a row lock (the
    /// first waits for the fixture's transaction, later ones for the first waiter's tuple lock — so not all name the fixture).
    /// </summary>
    private async Task WaitForSessionUpdatesWaitingAsync(long count)
    {
        for (var attempt = 0; attempt < 800; attempt++)
        {
            var waiting = await Admin.ScalarAsync<long>(_kit.Db, """
                SELECT count(*) FROM pg_stat_activity
                WHERE datname = current_database() AND usename = 'docrelay_control' AND wait_event_type = 'Lock'
                  AND query ILIKE 'UPDATE%identity%sessions%'
                """);
            if (waiting >= count)
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        throw new TimeoutException($"Fewer than {count} session updates ever waited for the fixture's row.\n{_kit.Errors()}");
    }

    /// <summary>
    /// CC-2's validator layer: a sign-in that read the credential (the old stamp) while MFA was on locks the account only
    /// after a disable committed. MFA is off now, so it gets a session — bound to the old stamp and revoked by nothing.
    /// Only the validator's stamp check refuses it, on first use.
    /// </summary>
    [Fact]
    public async Task CC_2_a_sign_in_racing_disable_gets_a_session_the_validator_refuses()
    {
        var enrolled = await _kit.EnrolledAsync();
        using (var granted = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaDisable))
        {
            _kit.AssertStatus(HttpStatusCode.OK, granted);
        }

        var other = await BrowserAsync();
        HttpResponseMessage disabled, signedIn;
        await using (var hold = await HoldAsync(await _kit.UserIdAsync(enrolled.Email)))
        {
            var disable = Disable(enrolled.Browser, enrolled.RecoveryCodes[0]);
            await WaitForWaitersAsync(1);
            var signIn = other.SignInAsync(enrolled.Email); // reads the credential with the stamp disable will rotate
            await WaitForWaitersAsync(2);
            await hold.ReleaseAsync();
            (disabled, signedIn) = (await disable, await signIn);
        }

        _kit.AssertStatus(HttpStatusCode.NoContent, disabled);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        Assert.Equal("authenticated", (await MfaTestKit.JsonAsync(signedIn)).GetProperty("state").GetString());
        Assert.NotNull(other.SessionCookie); // a session was minted …
        Assert.Equal(HttpStatusCode.Unauthorized, await StateOfAsync(other)); // … and is refused on first use
        Assert.Equal(1L, await _kit.ValidSessionsAsync(enrolled.Email));
    }

    /// <summary>TO-2, the sign-in × step-up variant: one TOTP code at a challenge and at a step-up in parallel takes effect once.</summary>
    [Fact]
    public async Task TO_2_one_code_at_sign_in_and_step_up_in_parallel_has_one_effect()
    {
        var enrolled = await _kit.EnrolledAsync();
        var (device, challenge) = await _kit.ChallengedAsync(enrolled.Email, browser: await BrowserAsync());
        var code = await _kit.CodeAsync(enrolled.Secret);

        HttpResponseMessage verified, steppedUp;
        await using (var hold = await HoldAsync(await _kit.UserIdAsync(enrolled.Email)))
        {
            var verify = MfaTestKit.VerifyAsync(device, challenge, code);
            var stepUp = _kit.StepUpAsync(enrolled.Browser.On(_kit.Host), StepUpActions.MfaSetup, code: code);
            await WaitForWaitersAsync(2);
            await hold.ReleaseAsync();
            (verified, steppedUp) = (await verify, await stepUp);
        }

        var successes = new[] { verified.StatusCode == HttpStatusCode.OK, steppedUp.StatusCode == HttpStatusCode.OK }.Count(static ok => ok);
        Assert.Equal(1, successes);
        Assert.Contains(verified.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized });
        Assert.Contains(steppedUp.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.UnprocessableEntity });
        Assert.Equal(verified.StatusCode == HttpStatusCode.OK ? 2L : 1L, await _kit.ValidSessionsAsync(enrolled.Email));
    }

    /// <summary>
    /// CH-3 under a held lock: a challenge that expires while its verification waits for the account lock is judged with
    /// the time read after the lock — refused, even with a recovery code (time-independent), which stays unspent.
    /// </summary>
    [Fact]
    public async Task CH_3_a_challenge_expiring_during_the_lock_wait_is_refused()
    {
        var enrolled = await _kit.EnrolledAsync();
        var (device, challenge) = await _kit.ChallengedAsync(enrolled.Email, browser: await BrowserAsync());

        HttpResponseMessage verified;
        await using (var hold = await HoldAsync(await _kit.UserIdAsync(enrolled.Email)))
        {
            var verify = MfaTestKit.VerifyAsync(device, challenge, enrolled.RecoveryCodes[0]);
            await WaitForWaitersAsync(1);
            _kit.Time.Advance(MfaLifetimes.Challenge + TimeSpan.FromSeconds(1));
            await hold.ReleaseAsync();
            verified = await verify;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, verified.StatusCode);
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_recovery_codes WHERE used_at IS NOT NULL"));
        Assert.Equal(1L, await _kit.ValidSessionsAsync(enrolled.Email));
    }

    /// <summary>I-M2 for recovery codes: one recovery code on two challenges in parallel takes effect once.</summary>
    [Fact]
    public async Task RC_3_one_recovery_code_in_parallel_has_one_effect()
    {
        var enrolled = await _kit.EnrolledAsync();
        var (first, a) = await _kit.ChallengedAsync(enrolled.Email, browser: await BrowserAsync());
        var (second, b) = await _kit.ChallengedAsync(enrolled.Email, browser: await BrowserAsync());

        HttpResponseMessage[] answers;
        await using (var hold = await HoldAsync(await _kit.UserIdAsync(enrolled.Email)))
        {
            var racing = new[] { MfaTestKit.VerifyAsync(first, a, enrolled.RecoveryCodes[0]), MfaTestKit.VerifyAsync(second, b, enrolled.RecoveryCodes[0]) };
            await WaitForWaitersAsync(2);
            await hold.ReleaseAsync();
            answers = await Task.WhenAll(racing);
        }

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Unauthorized], answers.Select(static r => r.StatusCode).Order());
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_recovery_codes WHERE used_at IS NOT NULL"));
        Assert.Equal(2L, await _kit.ValidSessionsAsync(enrolled.Email));
    }

    /// <summary>Criterion 3 under concurrency: one step-up grant, two parallel setups — consumed once (one 200, one 403).</summary>
    [Fact]
    public async Task SU_1_one_grant_consumed_by_two_parallel_operations_takes_effect_once()
    {
        var (email, browser) = await _kit.SignedInAsync();
        using (var granted = await _kit.StepUpAsync(browser, StepUpActions.MfaSetup))
        {
            _kit.AssertStatus(HttpStatusCode.OK, granted);
        }

        var userId = await _kit.UserIdAsync(email);
        HttpResponseMessage[] answers;
        await using (var hold = await HoldAsync(userId))
        {
            var racing = new[]
            {
                browser.On(_kit.Host).SendAsync(HttpMethod.Post, "/me/mfa/setup", null),
                browser.On(_kit.Host).SendAsync(HttpMethod.Post, "/me/mfa/setup", null),
            };
            await WaitForWaitersAsync(2);
            await hold.ReleaseAsync();
            answers = await Task.WhenAll(racing);
        }

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Forbidden], answers.Select(static r => r.StatusCode).Order());
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_setups WHERE user_id = $1", userId));
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.step_up_grants WHERE user_id = $1 AND consumed_at IS NOT NULL", userId));
    }

    /// <summary>RS-58 on its own (the upsert's last layer under CC-1): enabling over an active authenticator changes nothing.</summary>
    [Fact]
    public async Task CC_1_the_enable_upsert_never_replaces_an_active_authenticator()
    {
        var enrolled = await _kit.EnrolledAsync();
        var userId = await _kit.UserIdAsync(enrolled.Email);
        var before = await Admin.ScalarAsync<byte[]>(_kit.Db, "SELECT protected_secret FROM identity.mfa_authenticators WHERE user_id = $1", userId);
        await using var scope = _kit.Host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IMfaStore>();
        var transaction = scope.ServiceProvider.GetRequiredService<DocRelay.BuildingBlocks.Application.Transactions.IControlPlaneTransaction>();
        var now = await _kit.NowAsync();
        var (enabled, after) = await transaction.ExecuteAsync(DocRelay.BuildingBlocks.Application.Transactions.ControlPlaneTransactionOptions.UnscopedRollbackOnly,
            async ct =>
            {
                var result = await store.EnableAuthenticatorAsync(userId, [1, 2, 3, 4], lastUsedStep: 0, now, ct);
                var state = await store.FindAuthenticatorAsync(userId, ct);
                return DocRelay.BuildingBlocks.Application.Transactions.TransactionOutcome.Rollback((result, state));
            }, TestContext.Current.CancellationToken);

        Assert.False(enabled);
        Assert.NotNull(after);
        Assert.True(after!.Active);
        Assert.Equal(before, await Admin.ScalarAsync<byte[]>(_kit.Db, "SELECT protected_secret FROM identity.mfa_authenticators WHERE user_id = $1", userId));
    }
}

/// <summary>
/// RL-2 (I-M8, atomicity; RL-2' since I04-SEC-01): 30 parallel wrong TOTP codes for one account — five challenges,
/// step-up and disable — sent alternately to two API processes. Each process admits two per account, so four queue behind
/// the account lock (more than the remaining budget) and the other 26 are refused by admission at once; then the lock is
/// released. The budget is checked, the code verified and the failure recorded under
/// that lock, so at most the remaining budget is evaluated: TOTP evaluations are counted through the secret protector
/// (each evaluation unprotects the secret once), and with a fresh budget the third failure starts the first cooldown, so
/// exactly three are evaluated and every other request is the canonical 429.
/// </summary>
public sealed class MfaBruteForceRaceTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly EvaluationCounter _evaluations = new();
    private MfaTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await MfaTestKit.CreateAsync(fixture, nameof(MfaBruteForceRaceTests), services =>
    {
        var inner = services.Last(static d => d.ServiceType == typeof(IMfaSecretProtector));
        services.Replace(ServiceDescriptor.Scoped<IMfaSecretProtector>(sp =>
            new CountingProtector((IMfaSecretProtector)ActivatorUtilities.CreateInstance(sp, inner.ImplementationType!), _evaluations)));
    });

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class EvaluationCounter
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Add() => Interlocked.Increment(ref _count);

        public void Reset() => Volatile.Write(ref _count, 0);
    }

    private sealed class CountingProtector(IMfaSecretProtector inner, EvaluationCounter counter) : IMfaSecretProtector
    {
        public byte[] Protect(Guid userId, byte[] secret) => inner.Protect(userId, secret);

        public byte[]? TryUnprotect(Guid userId, byte[] protectedSecret)
        {
            counter.Add();
            return inner.TryUnprotect(userId, protectedSecret);
        }
    }

    [Fact]
    public async Task RL_2_parallel_wrong_codes_evaluate_at_most_the_remaining_budget()
    {
        var enrolled = await _kit.EnrolledAsync();
        using (var granted = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaDisable))
        {
            _kit.AssertStatus(HttpStatusCode.OK, granted);
        }

        var challenges = new List<(SessionBrowser Browser, Guid Id)>();
        for (var i = 0; i < 5; i++)
        {
            challenges.Add(await _kit.ChallengedAsync(enrolled.Email, browser: await SessionBrowser.OpenAsync(_kit.Host, $"192.0.2.{10 + i}")));
        }

        var step = Totp.StepAt(await _kit.NowAsync());
        var wrong = Totp.Code(enrolled.Secret, step + 1_000); // far outside the tolerance: always wrong
        var userId = await _kit.UserIdAsync(enrolled.Email);
        var replica = await _kit.StartReplicaAsync();
        _evaluations.Reset();

        HttpResponseMessage[] answers;
        await using (var connection = new NpgsqlConnection(_kit.Db.AdminConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var hold = await connection.BeginTransactionAsync(Ct);
            await using (var command = new NpgsqlCommand("SELECT 1 FROM identity.users WHERE id = $1 FOR UPDATE", connection, hold))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = userId });
                await command.ExecuteNonQueryAsync(Ct);
            }

            // I04-SEC-01 RL-2': two API processes (each admits two operations per account), requests alternating between
            // them, so four reach the account lock — more than the remaining budget of three — and the other 26 are refused
            // by admission at once, while the lock is still held.
            var hosts = new[] { _kit.Host, replica };
            var racing = new List<Task<HttpResponseMessage>>();
            var n = 0;
            foreach (var (browser, id) in challenges)
            {
                for (var i = 0; i < 5; i++)
                {
                    racing.Add(MfaTestKit.VerifyAsync(browser.On(hosts[n++ % 2]), id, wrong));
                }
            }

            for (var i = 0; i < 3; i++)
            {
                racing.Add(_kit.StepUpAsync(enrolled.Browser.On(hosts[n++ % 2]), StepUpActions.MfaSetup, code: wrong));
            }

            for (var i = 0; i < 2; i++)
            {
                racing.Add(enrolled.Browser.On(hosts[n++ % 2]).SendAsync(HttpMethod.Post, "/me/mfa/disable", new { code = wrong }));
            }

            for (var attempt = 0; ; attempt++)
            {
                var waiting = await Admin.ScalarAsync<long>(_kit.Db, """
                    SELECT count(*) FROM pg_stat_activity
                    WHERE datname = current_database() AND usename = 'docrelay_control' AND wait_event_type = 'Lock'
                    """);
                if (waiting >= 4 && racing.Count(static t => t.IsCompleted) >= 26)
                {
                    Assert.Equal(4L, waiting);
                    break;
                }

                Assert.True(attempt < 800, "four requests never queued for the account lock with the rest refused");
                await Task.Delay(25, Ct);
            }

            Assert.All(racing.Where(static t => t.IsCompleted), static t => Assert.Equal(HttpStatusCode.TooManyRequests, t.Result.StatusCode));
            await hold.RollbackAsync(Ct);
            answers = await Task.WhenAll(racing);
        }

        var statuses = answers.Select(static a => a.StatusCode).ToList();
        Assert.Equal(30, statuses.Count);
        Assert.DoesNotContain(statuses, static s => (int)s >= 500);
        Assert.Equal(3, _evaluations.Count); // exactly the budget left before the first cooldown
        Assert.Equal(3, statuses.Count(static s => s is HttpStatusCode.Unauthorized or HttpStatusCode.UnprocessableEntity));
        Assert.Equal(27, statuses.Count(static s => s == HttpStatusCode.TooManyRequests));
        Assert.All(answers.Where(static a => a.StatusCode == HttpStatusCode.TooManyRequests), static a => Assert.NotNull(a.Headers.RetryAfter));
        Assert.Equal(3L, await _kit.CountAsync("SELECT failures::bigint FROM identity.mfa_failure_budgets WHERE user_id = $1 AND factor = 'totp'", userId));
        Assert.Equal(0L, await _kit.CountAsync("SELECT count(*) FROM identity.mfa_challenges WHERE user_id = $1 AND consumed_at IS NOT NULL", userId));
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.users WHERE id = $1 AND two_factor_enabled", userId));
    }
}
