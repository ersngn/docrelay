using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Application.Mfa;
using DocRelay.Identity.Domain.Mfa;
using DocRelay.Identity.Infrastructure.Mfa;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// I04-SEC-01 (design revision 2.1, §8 and §12): per-account admission against the real API and PostgreSQL. The three
/// reproductions of the control-pool exhaustion (PC_0: an account's own lock queue; R1: anonymous verify-email on a
/// confirmed account; R2: sign-outs on a session row) are kept as regression tests in their original setup — a fixture
/// holds a row until requests queue behind it, then another account signs in — and now assert the bounded behaviour:
/// at most two of one account's requests per process wait on its rows, the rest are refused at once, and the other
/// account authenticates during the hold. Synchronization polls pg_stat_activity with a bound; never a sleep. Synthetic data.
/// <para>What these tests prove is the bound on <b>one account's locking operations per process</b>; they do not claim
/// general pool availability under load from many accounts or addresses (a launch gate), and with several replicas each
/// process is bounded on its own (PC-4).</para>
/// </summary>
public sealed class AccountAdmissionTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);
    private MfaTestKit _kit = null!;
    private int _peer;

    public async ValueTask InitializeAsync() => _kit = await MfaTestKit.CreateAsync(fixture, nameof(AccountAdmissionTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Peer() => $"198.51.100.{Interlocked.Increment(ref _peer) % 250 + 1}";

    private static AccountAdmission Gate(TestApiHost host) => host.Services.GetRequiredService<AccountAdmission>();

    /// <summary>A row held FOR UPDATE on an admin connection until released or disposed (rolled back).</summary>
    private sealed class Hold(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        private bool _released;

        public int Pid => connection.ProcessID;

        public async Task ReleaseAsync()
        {
            if (!_released)
            {
                _released = true;
                await transaction.RollbackAsync(CancellationToken.None);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await ReleaseAsync();
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private async Task<Hold> HoldAsync(string table, Guid id)
    {
        var connection = new NpgsqlConnection(_kit.Db.AdminConnectionString);
        try
        {
            await connection.OpenAsync(Ct);
            var transaction = await connection.BeginTransactionAsync(Ct);
            await using var command = new NpgsqlCommand($"SELECT 1 FROM identity.{table} WHERE id = $1 FOR UPDATE", connection, transaction);
            command.Parameters.Add(new NpgsqlParameter { Value = id });
            Assert.Equal(1, Convert.ToInt32(await command.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture));
            return new Hold(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private Task<long> LockWaitersAsync() => Admin.ScalarAsync<long>(_kit.Db, """
        SELECT count(*) FROM pg_stat_activity
        WHERE datname = current_database() AND usename = 'docrelay_control' AND wait_event_type = 'Lock'
          AND wait_event IN ('tuple', 'transactionid')
        """);

    private async Task WaitForWaitersAsync(long count)
    {
        for (var attempt = 0; attempt < 800; attempt++)
        {
            if (await LockWaitersAsync() >= count)
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        throw new TimeoutException($"Fewer than {count} requests ever waited for the row lock.\n{_kit.Errors()}");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
    {
        for (var attempt = 0; attempt < 800; attempt++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        throw new TimeoutException(what);
    }

    /// <summary>The first <paramref name="count"/> responses to complete — while the caller still holds the row.</summary>
    private static async Task<List<HttpResponseMessage>> FirstCompletedAsync(IEnumerable<Task<HttpResponseMessage>> requests, int count)
    {
        var pending = requests.ToList();
        var done = new List<HttpResponseMessage>();
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        bound.CancelAfter(Bound);
        while (done.Count < count)
        {
            var next = await Task.WhenAny(pending).WaitAsync(bound.Token); // a request that waited instead of being refused fails here
            pending.Remove(next);
            done.Add(await next);
        }

        return done;
    }

    private static void AssertRefused(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
        Assert.False(response.Headers.TryGetValues("Set-Cookie", out var cookies)
                     && cookies.Any(static c => c.StartsWith(SessionBrowser.SessionCookieName, StringComparison.Ordinal)));
    }

    /// <summary>B signs in and uses its session (state and a step-up) on the given host while A's row is still held.</summary>
    private async Task AssertOtherAccountAuthenticatesAsync(TestApiHost host, string emailB)
    {
        var b = await SessionBrowser.OpenAsync(host, Peer());
        using (var signIn = await b.SignInAsync(emailB).WaitAsync(Bound, Ct))
        {
            _kit.AssertStatus(HttpStatusCode.OK, signIn);
        }

        await b.RefreshCsrfAsync();
        using (var state = await b.SendAsync(HttpMethod.Get, "/auth/session", null, withCsrf: false).WaitAsync(Bound, Ct))
        {
            _kit.AssertStatus(HttpStatusCode.OK, state);
        }

        using var stepUp = await _kit.StepUpAsync(b, StepUpActions.MfaSetup).WaitAsync(Bound, Ct);
        _kit.AssertStatus(HttpStatusCode.OK, stepUp);
    }

    /// <summary>
    /// An Account-bucket occupant: a step-up (it waits at the account lock, then checks the password). Since I04-SEC-02 a
    /// revocation of an unknown target no longer waits (404 from the pre-read), so it cannot occupy a slot.
    /// </summary>
    private Task<HttpResponseMessage> Occupy(SessionBrowser browser, TestApiHost? host = null, CancellationToken? cancellation = null) =>
        browser.On(host ?? _kit.Host).SendAsync(HttpMethod.Post, "/me/step-up",
            new Dictionary<string, object?> { ["action"] = StepUpActions.MfaDisable, ["password"] = SessionTestKit.Passphrase }, cancellation: cancellation);

    private Task<HttpResponseMessage> Revoke(SessionBrowser browser, Guid target, CancellationToken? cancellation = null) =>
        browser.On(_kit.Host).SendAsync(HttpMethod.Delete, $"/me/sessions/{target}", null, cancellation: cancellation);

    private static Dictionary<string, object?> VerifyBody(string token) => new()
    {
        ["token"] = token, ["displayName"] = "Synthetic Owner", ["password"] = SessionTestKit.Passphrase, ["acceptTerms"] = true,
        ["termsVersion"] = IdentityHarness.TermsVersion, ["locale"] = "en",
    };

    /// <summary>A well-formed verification token naming the account (its id is not secret) with random, wrong bytes.</summary>
    private static string ForgedToken(Guid accountId)
    {
        var raw = new byte[48];
        Assert.True(accountId.TryWriteBytes(raw.AsSpan(0, 16), bigEndian: true, out _));
        System.Security.Cryptography.RandomNumberGenerator.Fill(raw.AsSpan(16));
        return System.Buffers.Text.Base64Url.EncodeToString(raw);
    }

    /// <summary>Status, every header except Date (sorted), and the body with the Problem Details traceId removed.</summary>
    private static async Task<string> SignatureAsync(HttpResponseMessage response)
    {
        var headers = response.Headers.Concat(response.Content.Headers)
            .Where(static h => !h.Key.Equals("Date", StringComparison.OrdinalIgnoreCase))
            .Select(static h => $"{h.Key.ToLowerInvariant()}: {string.Join(",", h.Value)}")
            .Order(StringComparer.Ordinal);
        var body = await response.Content.ReadAsStringAsync(Ct);
        if (response.Content.Headers.ContentType?.MediaType == "application/problem+json")
        {
            var problem = JsonNode.Parse(body)!.AsObject();
            problem.Remove("traceId");
            body = problem.ToJsonString();
        }

        return $"{(int)response.StatusCode}\n{string.Join("\n", headers)}\n{body}";
    }

    /// <summary>PC-1 (regression of reproduction PC_0): one account's lock queue no longer exhausts the control pool.</summary>
    [Fact]
    public async Task PC_1_one_accounts_lock_queue_is_bounded_and_another_account_authenticates()
    {
        var (emailA, a) = await _kit.SignedInAsync();
        var emailB = await _kit.Sessions.ActivatedAccountAsync(_kit.Host);
        var userA = await _kit.UserIdAsync(emailA);
        using (var grant = await _kit.StepUpAsync(a, StepUpActions.MfaSetup))
        {
            _kit.AssertStatus(HttpStatusCode.OK, grant); // lets beginMfaSetup past its step-up gate to the account lock
        }

        List<Task<HttpResponseMessage>> queued;
        await using (var hold = await HoldAsync("users", userA))
        {
            // Mixed Account operations of A sharing its bucket: step-ups and MFA setups (both lock A's row).
            queued = [.. Enumerable.Range(0, 10).Select(i => i % 2 == 0 ? Occupy(a) : a.On(_kit.Host).SendAsync(HttpMethod.Post, "/me/mfa/setup", null))];
            await WaitForWaitersAsync(2);
            var refused = await FirstCompletedAsync(queued, 8);
            foreach (var response in refused)
            {
                AssertRefused(response);
                Assert.Equal("RATE_LIMITED", await MfaTestKit.CodeOfAsync(response));
            }

            Assert.Equal(2, await LockWaitersAsync());
            Assert.Equal(2, Gate(_kit.Host).InFlight(AdmissionBucket.Account, userA));

            await AssertOtherAccountAuthenticatesAsync(_kit.Host, emailB);
            Assert.Equal(2, await LockWaitersAsync()); // the hold is still in place
            await hold.ReleaseAsync();
        }

        var answers = await Task.WhenAll(queued);
        Assert.Equal(2, answers.Count(static r => r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Forbidden)); // the admitted two complete normally
        Assert.Equal(8, answers.Count(static r => r.StatusCode == HttpStatusCode.TooManyRequests));
        Assert.Equal(0, Gate(_kit.Host).Entries);
    }

    /// <summary>PC-4: the bound is per process — a second replica admits its own two; B is unaffected on both.</summary>
    [Fact]
    public async Task PC_4_each_replica_bounds_its_own_pool()
    {
        var replica = await _kit.StartReplicaAsync();
        var (emailA, a) = await _kit.SignedInAsync();
        var emailB = await _kit.Sessions.ActivatedAccountAsync(_kit.Host);
        var userA = await _kit.UserIdAsync(emailA);

        List<Task<HttpResponseMessage>> queued;
        await using (var hold = await HoldAsync("users", userA))
        {
            queued = [.. Enumerable.Range(0, 6).Select(_ => Occupy(a))];
            await WaitForWaitersAsync(2);
            Assert.All(await FirstCompletedAsync(queued, 4), AssertRefused);

            var onReplica = new[] { Occupy(a, replica), Occupy(a, replica), Occupy(a, replica) };
            queued.AddRange(onReplica);
            await WaitForWaitersAsync(4);
            Assert.All(await FirstCompletedAsync(onReplica, 1), AssertRefused);
            Assert.Equal(4, await LockWaitersAsync());
            Assert.Equal(2, Gate(replica).InFlight(AdmissionBucket.Account, userA));

            await AssertOtherAccountAuthenticatesAsync(_kit.Host, emailB);
            await AssertOtherAccountAuthenticatesAsync(replica, emailB);
            await hold.ReleaseAsync();
        }

        var answers = await Task.WhenAll(queued);
        Assert.Equal(4, answers.Count(static r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(0, Gate(_kit.Host).Entries);
        Assert.Equal(0, Gate(replica).Entries);
    }

    /// <summary>
    /// PC-5 (regression of reproduction R1): anonymous verify-email requests with forged tokens naming a confirmed account
    /// never wait on its row; they answer the same invalid-token problem as an unknown id and a pending id's bad token.
    /// </summary>
    [Fact]
    public async Task PC_5_anonymous_verify_email_never_waits_on_a_confirmed_account_and_stays_enumeration_safe()
    {
        var (emailA, _) = await _kit.SignedInAsync();
        var emailB = await _kit.Sessions.ActivatedAccountAsync(_kit.Host);
        var userA = await _kit.UserIdAsync(emailA);
        var anonymous = await SessionBrowser.OpenAsync(_kit.Host, Peer());

        await using (var hold = await HoldAsync("users", userA))
        {
            var queued = Enumerable.Range(0, 10)
                .Select(_ => anonymous.SendAsync(HttpMethod.Post, "/auth/email/verify", VerifyBody(ForgedToken(userA)))).ToList();
            // All ten answer while the row is held: none waits on it. Each is the invalid-token 400, or — when more than two
            // for this id happen to be in flight at once — the Verification bucket's 429 (design §12.5 m-1).
            var answers = await FirstCompletedAsync(queued, 10);
            Assert.All(answers, r => Assert.True(r.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.TooManyRequests, $"{r.StatusCode}"));
            Assert.All(answers.Where(static r => r.StatusCode == HttpStatusCode.TooManyRequests), AssertRefused);
            Assert.Contains(answers, static r => r.StatusCode == HttpStatusCode.BadRequest);
            Assert.Equal(0, await LockWaitersAsync());
            await AssertOtherAccountAuthenticatesAsync(_kit.Host, emailB);
            await hold.ReleaseAsync();
        }

        // Enumeration safety: confirmed, unknown and pending-with-a-bad-token give one answer.
        var pendingEmail = SessionTestKit.NewEmail();
        await _kit.Sessions.PendingAccountAsync(_kit.Host, pendingEmail);
        var pending = await _kit.UserIdAsync(pendingEmail);
        var signatures = new List<string>();
        foreach (var id in new[] { userA, Guid.CreateVersion7(), pending })
        {
            var client = await SessionBrowser.OpenAsync(_kit.Host, Peer());
            using var answer = await client.SendAsync(HttpMethod.Post, "/auth/email/verify", VerifyBody(ForgedToken(id)));
            Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
            signatures.Add(await SignatureAsync(answer));
        }

        Assert.Single(signatures.Distinct());
    }

    /// <summary>PC-5b: a pending account's row (the locking verify path) is bounded too: two wait, the rest are refused.</summary>
    [Fact]
    public async Task PC_5b_verify_email_on_a_pending_account_is_bounded()
    {
        var emailB = await _kit.Sessions.ActivatedAccountAsync(_kit.Host);
        var pendingEmail = SessionTestKit.NewEmail();
        await _kit.Sessions.PendingAccountAsync(_kit.Host, pendingEmail);
        var pending = await _kit.UserIdAsync(pendingEmail);
        var anonymous = await SessionBrowser.OpenAsync(_kit.Host, Peer());

        List<Task<HttpResponseMessage>> queued;
        await using (var hold = await HoldAsync("users", pending))
        {
            queued = [.. Enumerable.Range(0, 10).Select(_ => anonymous.SendAsync(HttpMethod.Post, "/auth/email/verify", VerifyBody(ForgedToken(pending))))];
            await WaitForWaitersAsync(2);
            Assert.All(await FirstCompletedAsync(queued, 8), AssertRefused);
            Assert.Equal(2, await LockWaitersAsync());
            Assert.Equal(2, Gate(_kit.Host).InFlight(AdmissionBucket.Verification, pending));
            await AssertOtherAccountAuthenticatesAsync(_kit.Host, emailB);
            await hold.ReleaseAsync();
        }

        var answers = await Task.WhenAll(queued);
        Assert.Equal(2, answers.Count(static r => r.StatusCode == HttpStatusCode.BadRequest));
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.users WHERE id = $1 AND NOT email_confirmed", pending));
        Assert.Equal(0, Gate(_kit.Host).Entries);
    }

    /// <summary>
    /// PC-5R / V2-E: verification reissue for a pending address is bounded, and a refused reissue answers the very same
    /// acknowledgement as an unknown or a confirmed address (no 429 that would reveal a pending account).
    /// </summary>
    [Fact]
    public async Task PC_5R_reissue_is_bounded_and_every_answer_is_the_same_acknowledgement()
    {
        var emailB = await _kit.Sessions.ActivatedAccountAsync(_kit.Host);
        var pendingEmail = SessionTestKit.NewEmail();
        await _kit.Sessions.PendingAccountAsync(_kit.Host, pendingEmail);
        var pending = await _kit.UserIdAsync(pendingEmail);

        using var refusals = new RefusalRecorder(_kit.Host);
        List<Task<HttpResponseMessage>> queued;
        var signatures = new List<string>();
        await using (var hold = await HoldAsync("users", pending))
        {
            var clients = new List<SessionBrowser>();
            for (var i = 0; i < 10; i++)
            {
                clients.Add(await SessionBrowser.OpenAsync(_kit.Host, Peer()));
            }

            queued = [.. clients.Select(c => c.SendAsync(HttpMethod.Post, "/auth/email/resend", new { email = pendingEmail, locale = "en" }))];
            await WaitForWaitersAsync(2);
            var refused = await FirstCompletedAsync(queued, 8);
            Assert.Equal(2, await LockWaitersAsync());
            foreach (var answer in refused)
            {
                Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
                signatures.Add(await SignatureAsync(answer));
            }

            await AssertOtherAccountAuthenticatesAsync(_kit.Host, emailB);
            await hold.ReleaseAsync();
        }

        foreach (var answer in await Task.WhenAll(queued))
        {
            signatures.Add(await SignatureAsync(answer));
        }

        foreach (var email in new[] { SessionTestKit.NewEmail(), emailB })
        {
            var client = await SessionBrowser.OpenAsync(_kit.Host, Peer());
            using var answer = await client.SendAsync(HttpMethod.Post, "/auth/email/resend", new { email, locale = "en" });
            signatures.Add(await SignatureAsync(answer));
        }

        Assert.Single(signatures.Distinct()); // refused, admitted, unknown and confirmed: one answer
        refusals.AssertOnly("reissue", "verification", 8, pending.ToString(), pendingEmail);
        Assert.Equal(0, Gate(_kit.Host).Entries);
    }

    /// <summary>
    /// PC-6 / O1-T (regression of reproduction R2): sign-outs of one session are bounded; a refused sign-out is 429, keeps
    /// the cookie and leaves the session valid; every 204 means the session row is revoked.
    /// </summary>
    [Fact]
    public async Task PC_6_sign_outs_are_bounded_and_never_report_success_without_a_revocation()
    {
        var (emailA, a) = await _kit.SignedInAsync();
        var emailB = await _kit.Sessions.ActivatedAccountAsync(_kit.Host);
        var userA = await _kit.UserIdAsync(emailA);
        var session = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT id FROM identity.sessions WHERE user_id = $1 AND revoked_at IS NULL", userA);
        using var refusals = new RefusalRecorder(_kit.Host);

        List<Task<HttpResponseMessage>> queued;
        await using (var hold = await HoldAsync("sessions", session))
        {
            queued = [.. Enumerable.Range(0, 10).Select(_ => a.On(_kit.Host).SendAsync(HttpMethod.Delete, "/auth/session", null))];
            await WaitForWaitersAsync(2);
            Assert.All(await FirstCompletedAsync(queued, 8), AssertRefused);
            Assert.Equal(2, await LockWaitersAsync());
            Assert.Equal(2, Gate(_kit.Host).InFlight(AdmissionBucket.Revocation, userA)); // T-5: the Revocation bucket
            Assert.Equal(0, Gate(_kit.Host).InFlight(AdmissionBucket.Account, userA));
            Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.sessions WHERE id = $1 AND revoked_at IS NULL", session));
            await AssertOtherAccountAuthenticatesAsync(_kit.Host, emailB);
            await hold.ReleaseAsync();
        }

        var answers = await Task.WhenAll(queued);
        Assert.Equal(2, answers.Count(static r => r.StatusCode == HttpStatusCode.NoContent));
        Assert.Equal(8, answers.Count(static r => r.StatusCode == HttpStatusCode.TooManyRequests));
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.sessions WHERE id = $1 AND revoked_at IS NOT NULL", session));
        Assert.Equal(0, Gate(_kit.Host).Entries);
        refusals.AssertOnly("sign_out", "revocation", 8, userA.ToString(), session.ToString(), emailA);
    }

    /// <summary>PC-6R: due last-seen refreshes are bounded; the refused ones are skipped and the requests answer at once.</summary>
    [Fact]
    public async Task PC_6R_refreshes_due_on_a_held_session_are_bounded_and_skipped_when_refused()
    {
        var (emailA, a) = await _kit.SignedInAsync();
        var emailB = await _kit.Sessions.ActivatedAccountAsync(_kit.Host);
        var userA = await _kit.UserIdAsync(emailA);
        var session = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT id FROM identity.sessions WHERE user_id = $1 AND revoked_at IS NULL", userA);
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET last_seen_at = now() - interval '5 minutes' WHERE id = $1", session);

        using var refusals = new RefusalRecorder(_kit.Host);
        List<Task<HttpResponseMessage>> queued;
        await using (var hold = await HoldAsync("sessions", session))
        {
            queued = [.. Enumerable.Range(0, 10).Select(_ => a.On(_kit.Host).SendAsync(HttpMethod.Get, "/auth/session", null, withCsrf: false))];
            await WaitForWaitersAsync(2);
            Assert.All(await FirstCompletedAsync(queued, 8), r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            Assert.Equal(2, await LockWaitersAsync());
            await AssertOtherAccountAuthenticatesAsync(_kit.Host, emailB);
            await hold.ReleaseAsync();
        }

        Assert.All(await Task.WhenAll(queued), r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(0, Gate(_kit.Host).Entries);
        refusals.AssertOnly("refresh", "account", 8, userA.ToString(), session.ToString(), emailA);
    }

    /// <summary>
    /// SO-1 (owner decision 2, option B): with A's slots full, a correct password is refused with exactly the answer of a
    /// wrong password — status, headers and body — and no cookie.
    /// </summary>
    [Fact]
    public async Task SO_1_a_refused_sign_in_after_a_correct_password_is_indistinguishable_from_a_wrong_password()
    {
        var (emailA, a) = await _kit.SignedInAsync();
        var userA = await _kit.UserIdAsync(emailA);
        var sessionsBefore = await _kit.CountAsync("SELECT count(*) FROM identity.sessions WHERE user_id = $1", userA);

        using var refusals = new RefusalRecorder(_kit.Host);
        List<Task<HttpResponseMessage>> queued;
        string correct, wrong;
        await using (var hold = await HoldAsync("users", userA))
        {
            queued = [Occupy(a), Occupy(a)];
            await WaitForWaitersAsync(2);

            var x = await SessionBrowser.OpenAsync(_kit.Host, Peer());
            using (var right = await x.SignInAsync(emailA).WaitAsync(Bound, Ct))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, right.StatusCode);
                correct = await SignatureAsync(right);
            }

            var y = await SessionBrowser.OpenAsync(_kit.Host, Peer());
            using (var bad = await y.SignInAsync(emailA, "Wrong-Synthetic-9!").WaitAsync(Bound, Ct))
            {
                wrong = await SignatureAsync(bad);
            }

            Assert.Null(x.SessionCookie);
            await hold.ReleaseAsync();
        }

        await Task.WhenAll(queued);
        Assert.Equal(wrong, correct);
        Assert.DoesNotContain("set-cookie: " + SessionBrowser.SessionCookieName, correct, StringComparison.Ordinal);
        Assert.Equal(sessionsBefore, await _kit.CountAsync("SELECT count(*) FROM identity.sessions WHERE user_id = $1", userA));
        refusals.AssertOnly("sign_in", "account", 1, userA.ToString(), emailA); // server-side only: the answer stayed identical
    }

    private async Task<string> SnapshotAsync(Guid userId) => string.Join("|", await Admin.ColumnAsync<string>(_kit.Db, """
        SELECT 'sessions:' || (SELECT count(*) FROM identity.sessions WHERE user_id = $1 AND revoked_at IS NULL)
        UNION ALL SELECT 'challenges:' || (SELECT count(*) || '/' || coalesce(sum(failed_attempts), 0) || '/' || count(consumed_at) FROM identity.mfa_challenges WHERE user_id = $1)
        UNION ALL SELECT 'grants:' || (SELECT count(*) || '/' || count(consumed_at) FROM identity.step_up_grants WHERE user_id = $1)
        UNION ALL SELECT 'setups:' || (SELECT count(*) FROM identity.mfa_setups WHERE user_id = $1)
        UNION ALL SELECT 'budgets:' || (SELECT coalesce(string_agg(factor || failures, ',' ORDER BY factor), '') FROM identity.mfa_failure_budgets WHERE user_id = $1)
        UNION ALL SELECT 'auth:' || (SELECT coalesce(max(last_used_step), -1) || '/' || count(disabled_at) FROM identity.mfa_authenticators WHERE user_id = $1)
        UNION ALL SELECT 'codes:' || (SELECT count(used_at) || '/' || count(revoked_at) FROM identity.mfa_recovery_codes WHERE user_id = $1)
        UNION ALL SELECT 'session-quotas:' || (SELECT coalesce(sum(permits_used), 0) FROM identity.request_quotas WHERE operation IN ('step_up_session', 'mfa_confirm_session'))
        UNION ALL SELECT 'user:' || (SELECT security_stamp || two_factor_enabled FROM identity.users WHERE id = $1)
        """, userId));

    /// <summary>
    /// PC-2: with A's two slots taken, every admitted operation of A is refused at once — before any lock, quota, budget
    /// or write. Sign-in answers the invalid-credential 401 (SO-1); the others the canonical 429.
    /// </summary>
    [Fact]
    public async Task PC_2_every_admitted_operation_is_refused_at_once_and_changes_nothing()
    {
        var enrolled = await _kit.EnrolledAsync();
        var userA = await _kit.UserIdAsync(enrolled.Email);
        var (challenger, challengeId) = await _kit.ChallengedAsync(enrolled.Email);
        using (var setupGrant = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaSetup, code: await _kit.CodeAsync(enrolled.Secret)))
        {
            _kit.AssertStatus(HttpStatusCode.OK, setupGrant);
        }

        using (var disableGrant = await _kit.StepUpAsync(enrolled.Browser, StepUpActions.MfaDisable))
        {
            _kit.AssertStatus(HttpStatusCode.OK, disableGrant);
        }

        var code = await _kit.CodeAsync(enrolled.Secret);
        var browser = enrolled.Browser;
        List<Task<HttpResponseMessage>> occupying;
        await using (var hold = await HoldAsync("users", userA))
        {
            occupying = [Occupy(browser), Occupy(browser)];
            await WaitForWaitersAsync(2);
            var before = await SnapshotAsync(userA);

            var operations = new (string Name, Func<Task<HttpResponseMessage>> Send)[]
            {
                ("verifySignInMfa", () => MfaTestKit.VerifyAsync(challenger, challengeId, code)),
                ("stepUp", () => _kit.StepUpAsync(browser.On(_kit.Host), StepUpActions.MfaDisable)),
                ("beginMfaSetup", () => browser.On(_kit.Host).SendAsync(HttpMethod.Post, "/me/mfa/setup", null)),
                ("confirmMfa", () => browser.On(_kit.Host).SendAsync(HttpMethod.Post, "/me/mfa/confirm", new { setupId = Guid.CreateVersion7(), code })),
                ("disableMfa", () => browser.On(_kit.Host).SendAsync(HttpMethod.Post, "/me/mfa/disable", new { code })),
            };
            foreach (var (name, send) in operations)
            {
                using var answer = await send().WaitAsync(Bound, Ct);
                Assert.True(answer.StatusCode == HttpStatusCode.TooManyRequests, $"{name}: expected 429, got {answer.StatusCode}\n{_kit.Errors()}");
                AssertRefused(answer);
            }

            var x = await SessionBrowser.OpenAsync(_kit.Host, Peer());
            using (var signIn = await x.SignInAsync(enrolled.Email).WaitAsync(Bound, Ct))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, signIn.StatusCode); // no challenge issued
            }

            Assert.Equal(before, await SnapshotAsync(userA));
            Assert.Equal(2, await LockWaitersAsync());
            await hold.ReleaseAsync();
        }

        await Task.WhenAll(occupying);
        Assert.Equal(0, Gate(_kit.Host).Entries);
    }

    /// <summary>PC-3 / G1-C: an admitted request aborted by its client while waiting releases its slot.</summary>
    [Fact]
    public async Task PC_3_a_cancelled_waiter_releases_its_slot()
    {
        var (emailA, a) = await _kit.SignedInAsync();
        var userA = await _kit.UserIdAsync(emailA);
        var gate = Gate(_kit.Host);

        await using var hold = await HoldAsync("users", userA);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var cancelled = Occupy(a, cancellation: abort.Token);
        var other = Occupy(a);
        await WaitForWaitersAsync(2);
        await abort.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await WaitUntilAsync(async () => await LockWaitersAsync() == 1 && gate.InFlight(AdmissionBucket.Account, userA) == 1,
            "the aborted waiter never left the lock queue or never released its slot");

        var again = Occupy(a); // the freed slot is admitted again: it waits at the same hold
        await WaitForWaitersAsync(2);
        using (var third = await Occupy(a).WaitAsync(Bound, Ct))
        {
            AssertRefused(third);
        }

        await hold.ReleaseAsync();
        Assert.Equal(HttpStatusCode.OK, (await other).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await again).StatusCode);
        Assert.Equal(0, gate.Entries);
    }

    /// <summary>
    /// V1-R: the anonymous Verification bucket is separate — with A's Account slots full, verify-email for A still answers
    /// (invalid token) at once and the Account waiters are unchanged.
    /// </summary>
    [Fact]
    public async Task V1_R_verification_requests_never_take_an_accounts_slots()
    {
        var (emailA, a) = await _kit.SignedInAsync();
        var userA = await _kit.UserIdAsync(emailA);
        await using var hold = await HoldAsync("users", userA);
        var occupying = new[] { Occupy(a), Occupy(a) };
        await WaitForWaitersAsync(2);

        var anonymous = await SessionBrowser.OpenAsync(_kit.Host, Peer());
        using (var answer = await anonymous.SendAsync(HttpMethod.Post, "/auth/email/verify", VerifyBody(ForgedToken(userA))).WaitAsync(Bound, Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        }

        Assert.Equal(2, Gate(_kit.Host).InFlight(AdmissionBucket.Account, userA));
        Assert.Equal(2, await LockWaitersAsync());
        await hold.ReleaseAsync();
        await Task.WhenAll(occupying);
    }

    /// <summary>The account's sessions: the browser's own (S1) plus <paramref name="more"/> fresh sign-ins (ids, newest last).</summary>
    private async Task<(string Email, Guid User, SessionBrowser S1Browser, Guid S1, List<(SessionBrowser Browser, Guid Id)> Others)> SessionsAsync(int more)
    {
        var (email, s1Browser) = await _kit.SignedInAsync();
        var user = await _kit.UserIdAsync(email);
        var s1 = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT id FROM identity.sessions WHERE user_id = $1 AND revoked_at IS NULL", user);
        var others = new List<(SessionBrowser, Guid)>();
        for (var i = 0; i < more; i++)
        {
            var browser = await SessionBrowser.OpenAsync(_kit.Host, Peer());
            using (var signedIn = await browser.SignInAsync(email))
            {
                _kit.AssertStatus(HttpStatusCode.OK, signedIn);
            }

            await browser.RefreshCsrfAsync();
            others.Add((browser, await Admin.ScalarAsync<Guid>(_kit.Db,
                "SELECT id FROM identity.sessions WHERE user_id = $1 AND revoked_at IS NULL ORDER BY id DESC LIMIT 1", user)));
        }

        return (email, user, s1Browser, s1, others);
    }

    /// <summary>
    /// T-1 (I-R1, R-S1 inverted): with A's two Account slots held by waiting step-ups of S1, the owner on S2 still gets a
    /// Revocation slot: revoking S1 is admitted (it waits at the account lock, then succeeds) and signing out S2 succeeds
    /// during the hold (it needs no account lock).
    /// </summary>
    [Fact]
    public async Task T_1_account_load_never_takes_revocation_capacity()
    {
        var (_, userA, s1Browser, s1, others) = await SessionsAsync(1);
        var (s2Browser, s2) = others[0];
        var gate = Gate(_kit.Host);

        List<Task<HttpResponseMessage>> occupying;
        Task<HttpResponseMessage> revokeS1;
        await using (var hold = await HoldAsync("users", userA))
        {
            occupying = [Occupy(s1Browser), Occupy(s1Browser)];
            await WaitForWaitersAsync(2);
            Assert.Equal(2, gate.InFlight(AdmissionBucket.Account, userA));

            // Queued after the two step-ups (WaitForWaitersAsync(2) first): PostgreSQL grants queued row locks first come,
            // first served, so the step-ups (on S1) run before S1 is revoked and answer 200.
            revokeS1 = Revoke(s2Browser, s1);
            await WaitForWaitersAsync(3); // admitted: it waits at the account lock behind the step-ups
            Assert.Equal(1, gate.InFlight(AdmissionBucket.Revocation, userA));

            using (var signedOut = await s2Browser.On(_kit.Host).SendAsync(HttpMethod.Delete, "/auth/session", null).WaitAsync(Bound, Ct))
            {
                _kit.AssertStatus(HttpStatusCode.NoContent, signedOut);
            }

            Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.sessions WHERE id = $1 AND revoked_at IS NOT NULL", s2));
            await hold.ReleaseAsync();
        }

        Assert.All(await Task.WhenAll(occupying), r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        _kit.AssertStatus(HttpStatusCode.NoContent, await revokeS1);
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.sessions WHERE id = $1 AND revoked_at IS NOT NULL", s1));
        Assert.Equal(0, gate.Entries);
    }

    /// <summary>
    /// T-2 (I-R2): every kind of invalid target — unknown, another account's valid session, own revoked, own absolute- and
    /// idle-expired, own of an earlier stamp — is the same 404 at once (during a hold of A's row), with no admission, no
    /// lock wait and no refusal counted.
    /// </summary>
    [Fact]
    public async Task T_2_invalid_targets_are_the_same_404_without_admission()
    {
        var (_, userA, s1Browser, _, others) = await SessionsAsync(4);
        var (emailB, _) = await _kit.SignedInAsync();
        var userB = await _kit.UserIdAsync(emailB);
        var foreign = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT id FROM identity.sessions WHERE user_id = $1 AND revoked_at IS NULL", userB);
        var (revoked, absolute, idle, stale) = (others[0].Id, others[1].Id, others[2].Id, others[3].Id);
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET revoked_at = clock_timestamp() WHERE id = $1", revoked);
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET expires_at = created_at + interval '1 microsecond', last_seen_at = created_at WHERE id = $1", absolute);
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET last_seen_at = now() - interval '31 minutes' WHERE id = $1", idle);
        await Admin.ExecAsync(_kit.Db, "UPDATE identity.sessions SET security_stamp_hash = sha256(gen_random_uuid()::text::bytea) WHERE id = $1", stale);

        using var refusals = new RefusalRecorder(_kit.Host);
        var signatures = new List<string>();
        await using (var hold = await HoldAsync("users", userA))
        {
            foreach (var target in new[] { Guid.CreateVersion7(), foreign, revoked, absolute, idle, stale })
            {
                using var answer = await Revoke(s1Browser, target).WaitAsync(Bound, Ct);
                Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
                signatures.Add(await SignatureAsync(answer));
            }

            Assert.Equal(0, await LockWaitersAsync());
            Assert.Equal(0, Gate(_kit.Host).Entries);
            await hold.ReleaseAsync();
        }

        Assert.Single(signatures.Distinct());
        Assert.Empty(refusals.Measurements);
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.sessions WHERE id = $1 AND revoked_at IS NULL", foreign));
    }

    /// <summary>
    /// T-3, T-4, T-7: three concurrent revocations of a valid S2 — two admitted (they wait at the held account row), the
    /// third a canonical 429 at once, counted once; with Revocation full an unknown target is still a 404 (pre-read first)
    /// and an Account operation is still admitted; after release the locked check decides: one 204, one 404.
    /// </summary>
    [Fact]
    public async Task T_3_4_7_the_revocation_bucket_is_bounded_independent_and_the_lock_decides()
    {
        var (emailA, userA, s1Browser, _, others) = await SessionsAsync(1);
        var s2 = others[0].Id;
        var gate = Gate(_kit.Host);
        using var refusals = new RefusalRecorder(_kit.Host);

        List<Task<HttpResponseMessage>> revocations;
        Task<HttpResponseMessage> stepUp;
        await using (var hold = await HoldAsync("users", userA))
        {
            revocations = [Revoke(s1Browser, s2), Revoke(s1Browser, s2), Revoke(s1Browser, s2)];
            await WaitForWaitersAsync(2);
            AssertRefused(Assert.Single(await FirstCompletedAsync(revocations, 1)));
            Assert.Equal(2, gate.InFlight(AdmissionBucket.Revocation, userA));

            using (var unknown = await Revoke(s1Browser, Guid.CreateVersion7()).WaitAsync(Bound, Ct))
            {
                Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode); // T-3: not 429
            }

            stepUp = Occupy(s1Browser); // T-7: Account admission is unaffected by a full Revocation bucket
            await WaitForWaitersAsync(3);
            Assert.Equal(1, gate.InFlight(AdmissionBucket.Account, userA));
            await hold.ReleaseAsync();
        }

        var answers = await Task.WhenAll(revocations);
        Assert.Equal(1, answers.Count(static r => r.StatusCode == HttpStatusCode.NoContent));
        Assert.Equal(1, answers.Count(static r => r.StatusCode == HttpStatusCode.NotFound));
        Assert.Equal(1, answers.Count(static r => r.StatusCode == HttpStatusCode.TooManyRequests));
        _kit.AssertStatus(HttpStatusCode.OK, await stepUp);
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.sessions WHERE id = $1 AND revoked_at IS NOT NULL", s2));
        Assert.Equal(0, gate.Entries);
        refusals.AssertOnly("revoke_session", "revocation", 1, userA.ToString(), s2.ToString(), emailA);

        var x = await SessionBrowser.OpenAsync(_kit.Host, Peer());
        using var signIn = await x.SignInAsync(emailA);
        _kit.AssertStatus(HttpStatusCode.OK, signIn);
    }

    /// <summary>T-8: an admitted revocation aborted by its client while waiting releases its Revocation slot.</summary>
    [Fact]
    public async Task T_8_a_cancelled_revocation_waiter_releases_its_slot()
    {
        var (_, userA, s1Browser, _, others) = await SessionsAsync(1);
        var s2 = others[0].Id;
        var gate = Gate(_kit.Host);

        await using var hold = await HoldAsync("users", userA);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var cancelled = Revoke(s1Browser, s2, abort.Token);
        await WaitForWaitersAsync(1);
        Assert.Equal(1, gate.InFlight(AdmissionBucket.Revocation, userA));
        await abort.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await WaitUntilAsync(async () => await LockWaitersAsync() == 0 && gate.InFlight(AdmissionBucket.Revocation, userA) == 0,
            "the aborted revocation never left the lock queue or never released its slot");

        var again = Revoke(s1Browser, s2);
        await WaitForWaitersAsync(1);
        Assert.Equal(1, gate.InFlight(AdmissionBucket.Revocation, userA));
        await hold.ReleaseAsync();
        _kit.AssertStatus(HttpStatusCode.NoContent, await again);
        Assert.Equal(0, gate.Entries);
    }
}

/// <summary>
/// Lease release on exceptions (I04-SEC-01 PC-3; I04-SEC-02 T-9, T-10, T-11): a store decorator throws from one member for
/// the test account only — on the step-up path (Account), inside an admitted revocation (Revocation), and in the
/// revocation's unlocked pre-read (before any admission).
/// </summary>
public sealed class AccountAdmissionFaultTests(PostgresFixture fixture) : IAsyncLifetime
{
    private MfaTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await MfaTestKit.CreateAsync(fixture, nameof(AccountAdmissionFaultTests),
        afterComposition: ThrowingMfaStore.Register);

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private AccountAdmission Gate => _kit.Host.Services.GetRequiredService<AccountAdmission>();

    private async Task<HttpStatusCode> WithFaultAsync(string member, Guid user, Func<Task<HttpResponseMessage>> send)
    {
        ThrowingMfaStore.Fail = (member, user);
        try
        {
            using var answer = await send();
            return answer.StatusCode;
        }
        finally
        {
            ThrowingMfaStore.Fail = null;
        }
    }

    /// <summary>T-10: exceptions in admitted Account operations (step-up) release their slots.</summary>
    [Fact]
    public async Task PC_3_an_exception_in_an_admitted_account_operation_releases_the_slot()
    {
        var (emailA, a) = await _kit.SignedInAsync();
        var userA = await _kit.UserIdAsync(emailA);
        for (var i = 0; i < 3; i++) // more failures than the limit: a leaked slot would make the third a 429
        {
            Assert.Equal(HttpStatusCode.InternalServerError,
                await WithFaultAsync(nameof(IMfaStore.LockAccountAsync), userA, () => _kit.StepUpAsync(a, StepUpActions.MfaDisable)));
        }

        Assert.Equal(0, Gate.Entries);
        using var ok = await _kit.StepUpAsync(a, StepUpActions.MfaDisable);
        _kit.AssertStatus(HttpStatusCode.OK, ok);
    }

    /// <summary>T-9: exceptions inside admitted revocations (valid target) release their Revocation slots.</summary>
    [Fact]
    public async Task T_9_an_exception_in_an_admitted_revocation_releases_the_slot()
    {
        var (emailA, a) = await _kit.SignedInAsync();
        var userA = await _kit.UserIdAsync(emailA);
        var second = await SessionBrowser.OpenAsync(_kit.Host);
        using (await second.SignInAsync(emailA))
        {
        }

        var target = await Admin.ScalarAsync<Guid>(_kit.Db,
            "SELECT id FROM identity.sessions WHERE user_id = $1 AND revoked_at IS NULL ORDER BY id DESC LIMIT 1", userA);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.InternalServerError, await WithFaultAsync(nameof(IMfaStore.RevokeOwnSessionAsync), userA,
                () => a.SendAsync(HttpMethod.Delete, $"/me/sessions/{target}", null)));
        }

        Assert.Equal(0, Gate.Entries);
        using var revoked = await a.SendAsync(HttpMethod.Delete, $"/me/sessions/{target}", null);
        _kit.AssertStatus(HttpStatusCode.NoContent, revoked);
    }

    /// <summary>T-11: a failing pre-read is a 500 with no lease taken, no refusal counted and nothing written.</summary>
    [Fact]
    public async Task T_11_a_failing_pre_read_takes_no_lease_and_changes_nothing()
    {
        var (emailA, a) = await _kit.SignedInAsync();
        var userA = await _kit.UserIdAsync(emailA);
        var second = await SessionBrowser.OpenAsync(_kit.Host);
        using (await second.SignInAsync(emailA))
        {
        }

        var target = await Admin.ScalarAsync<Guid>(_kit.Db,
            "SELECT id FROM identity.sessions WHERE user_id = $1 AND revoked_at IS NULL ORDER BY id DESC LIMIT 1", userA);
        using var refusals = new RefusalRecorder(_kit.Host);
        Assert.Equal(HttpStatusCode.InternalServerError, await WithFaultAsync(nameof(IMfaStore.ValidSessionExpiryAsync), userA,
            () => a.SendAsync(HttpMethod.Delete, $"/me/sessions/{target}", null)));
        Assert.Equal(0, Gate.Entries);
        Assert.Empty(refusals.Measurements);
        Assert.Equal(1L, await _kit.CountAsync("SELECT count(*) FROM identity.sessions WHERE id = $1 AND revoked_at IS NULL", target));
    }
}

/// <summary>A DispatchProxy decorator over the real <see cref="IMfaStore"/>: one member throws for one account.</summary>
public class ThrowingMfaStore : System.Reflection.DispatchProxy
{
    private IMfaStore _inner = null!;

    /// <summary>
    /// Process-wide switch: safe because only <see cref="AccountAdmissionFaultTests"/> registers this proxy and xUnit runs
    /// one class's tests serially. A new user of the proxy must not share it with tests that run in parallel.
    /// </summary>
    public static (string Member, Guid User)? Fail { get; set; }

    public static void Register(IServiceCollection services)
    {
        services.RemoveAll<IMfaStore>();
        services.AddScoped<MfaStore>();
        services.AddScoped<IMfaStore>(sp =>
        {
            var proxy = Create<IMfaStore, ThrowingMfaStore>();
            ((ThrowingMfaStore)(object)proxy)._inner = sp.GetRequiredService<MfaStore>();
            return proxy;
        });
    }

    protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (Fail is { } fail && targetMethod.Name == fail.Member
            && (args ?? []).Any(a => a is Guid id && id == fail.User || a is SessionValidity v && v.UserId == fail.User))
        {
            throw new InvalidOperationException("Injected store fault (I04-SEC-01 PC-3, I04-SEC-02 T-9/T-11).");
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (System.Reflection.TargetInvocationException error) when (error.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }
}

/// <summary>
/// Records the refusal counter of one host only (I04-SEC-02 T-13): the listener accepts the instrument when its meter was
/// created by that host's <see cref="IMeterFactory"/> (parallel test hosts never mix).
/// </summary>
internal sealed class RefusalRecorder : IDisposable
{
    private readonly System.Diagnostics.Metrics.MeterListener _listener = new();
    private readonly List<(long Value, Dictionary<string, string?> Tags)> _measurements = [];
    private readonly Lock _gate = new();

    public RefusalRecorder(TestApiHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var factory = host.Services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>();
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, factory) && instrument.Name == AccountAdmission.RefusalsInstrument)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var copy = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var tag in tags)
            {
                copy[tag.Key] = tag.Value?.ToString();
            }

            lock (_gate)
            {
                _measurements.Add((value, copy));
            }
        });
        _listener.Start();
    }

    public IReadOnlyList<(long Value, Dictionary<string, string?> Tags)> Measurements
    {
        get
        {
            lock (_gate)
            {
                return [.. _measurements];
            }
        }
    }

    /// <summary>Every measurement is +1 with exactly {operation, bucket} from the closed sets and never an identifier.</summary>
    public void AssertOnly(string operation, string bucket, int count, params string?[] identifiers)
    {
        var all = Measurements;
        Assert.Equal(count, all.Count);
        Assert.All(all, m =>
        {
            Assert.Equal(1, m.Value);
            Assert.Equal(["bucket", "operation"], m.Tags.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(operation, m.Tags["operation"]);
            Assert.Equal(bucket, m.Tags["bucket"]);
            Assert.DoesNotContain(m.Tags.Values, v => identifiers.Any(i => i is not null && string.Equals(v, i, StringComparison.OrdinalIgnoreCase)));
        });
    }

    public void Dispose() => _listener.Dispose();
}
