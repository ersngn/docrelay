using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Domain.Mfa;
using DocRelay.Identity.Infrastructure.Verification;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// I04 kit (design revision 3.1): the I02 session kit with one real API host whose Identity clock is the database clock
/// plus a test offset (<see cref="VerificationTime"/>), so each TOTP code can be taken from a fresh 30-second step and replay
/// prevention is exercised deliberately, never by waiting. Synthetic accounts and secrets only.
/// </summary>
internal sealed class MfaTestKit : IAsyncDisposable
{
    private readonly List<TestApiHost> _replicas = [];
    private IDictionary<string, string?>? _settings;
    private Action<IServiceCollection>? _composition;

    private MfaTestKit(SessionTestKit sessions, TestApiHost host, VerificationTime time)
    {
        Sessions = sessions;
        Host = host;
        Time = time;
    }

    public SessionTestKit Sessions { get; }

    public TestApiHost Host { get; }

    public VerificationTime Time { get; }

    public IsolatedDatabase Db => Sessions.Db;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<MfaTestKit> CreateAsync(PostgresFixture fixture, string owner, Action<IServiceCollection>? afterComposition = null,
        IDictionary<string, string?>? settings = null)
    {
        var sessions = await SessionTestKit.CreateAsync(fixture, owner);
        var time = new VerificationTime();
        void Compose(IServiceCollection services)
        {
            services.AddSingleton(time);
            services.AddScoped<DatabaseVerificationClock>();
            services.Replace(ServiceDescriptor.Scoped<IVerificationClock, TestVerificationClock>());
            afterComposition?.Invoke(services);
        }

        var host = await sessions.StartAsync(settings, afterComposition: Compose);
        return new MfaTestKit(sessions, host, time) { _settings = settings, _composition = Compose };
    }

    /// <summary>A second API process on the same database, key ring and test clock (its own pool and admission gate).</summary>
    public async Task<TestApiHost> StartReplicaAsync()
    {
        var replica = await Sessions.StartReplicaAsync(_settings, _composition);
        _replicas.Add(replica);
        return replica;
    }

    /// <summary>An activated account signed in (no MFA yet).</summary>
    public async Task<(string Email, SessionBrowser Browser)> SignedInAsync(bool rememberMe = false)
    {
        var email = await Sessions.ActivatedAccountAsync(Host);
        var browser = await SessionBrowser.OpenAsync(Host);
        using var signedIn = await browser.SignInAsync(email, rememberMe: rememberMe);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        await browser.RefreshCsrfAsync(); // tokens are bound to the session
        return (email, browser);
    }

    public Task<HttpResponseMessage> StepUpAsync(SessionBrowser browser, string action, string? passphrase = null, string? code = null,
        Guid? resource = null)
    {
        var body = new Dictionary<string, object?> { ["action"] = action, ["password"] = passphrase ?? SessionTestKit.Passphrase };
        if (code is not null)
        {
            body["mfaCode"] = code;
        }

        if (resource is not null)
        {
            body["resourceId"] = resource;
        }

        return browser.SendAsync(HttpMethod.Post, "/me/step-up", body);
    }

    /// <summary>Step-up for <c>mfa.setup</c>, then <c>beginMfaSetup</c>: the setup id and the secret decoded from the Key URI.</summary>
    public async Task<(Guid SetupId, byte[] Secret)> BeginSetupAsync(SessionBrowser browser)
    {
        using (var granted = await StepUpAsync(browser, StepUpActions.MfaSetup))
        {
            AssertStatus(HttpStatusCode.OK, granted);
        }

        using var setup = await browser.SendAsync(HttpMethod.Post, "/me/mfa/setup", null);
        AssertStatus(HttpStatusCode.OK, setup);
        var body = await JsonAsync(setup);
        var uri = new Uri(body.GetProperty("otpAuthUri").GetString()!);
        var secret = System.Web.HttpUtility.ParseQueryString(uri.Query)["secret"]!;
        return (body.GetProperty("setupId").GetGuid(), Base32Decode(secret));
    }

    /// <summary>The code of a fresh step: the clock moves 30 seconds forward first, so the step was never used.</summary>
    public async Task<string> CodeAsync(byte[] secret)
    {
        Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        var step = Totp.StepAt(await NowAsync());
        return Totp.Code(secret, step);
    }

    /// <summary>The code of the current step without moving the clock (to replay a step on purpose).</summary>
    public async Task<string> CurrentCodeAsync(byte[] secret)
    {
        var step = Totp.StepAt(await NowAsync());
        return Totp.Code(secret, step);
    }

    public async Task<DateTimeOffset> NowAsync() => await Admin.ScalarAsync<DateTimeOffset>(Db, "SELECT clock_timestamp()") + Time.Offset;

    /// <summary>An account with MFA enrolled through the API: its browser (signed in, replaced session), secret and codes.</summary>
    public async Task<Enrolled> EnrolledAsync(bool rememberMe = false)
    {
        var (email, browser) = await SignedInAsync(rememberMe);
        var (setupId, secret) = await BeginSetupAsync(browser);
        using var confirmed = await browser.SendAsync(HttpMethod.Post, "/me/mfa/confirm", new { setupId, code = await CodeAsync(secret) });
        AssertStatus(HttpStatusCode.OK, confirmed);
        var codes = (await JsonAsync(confirmed)).GetProperty("codes").EnumerateArray().Select(static c => c.GetString()!).ToList();
        await browser.RefreshCsrfAsync();
        return new Enrolled(email, browser, secret, codes);
    }

    /// <summary>The first sign-in step of an MFA account in a new browser: the browser (holding the challenge cookie) and the id.</summary>
    public async Task<(SessionBrowser Browser, Guid ChallengeId)> ChallengedAsync(string email, bool rememberMe = false, SessionBrowser? browser = null)
    {
        browser ??= await SessionBrowser.OpenAsync(Host);
        using var response = await browser.SignInAsync(email, rememberMe: rememberMe);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonAsync(response);
        Assert.Equal("mfa_required", body.GetProperty("state").GetString());
        return (browser, body.GetProperty("challengeId").GetGuid());
    }

    public static Task<HttpResponseMessage> VerifyAsync(SessionBrowser browser, Guid challengeId, string code) =>
        browser.SendAsync(HttpMethod.Post, "/auth/mfa/verify", new { challengeId, code });

    /// <summary>The captured server exceptions (types and messages; synthetic data only), for assertion messages.</summary>
    public string Errors() => string.Join("\n", Sessions.Logs.Events.Where(static e => e.Exception is not null)
        .Select(static e => e.Exception!.GetType().Name + ": " + e.Exception.Message + " @ " + e.Exception.StackTrace?.Split('\n').FirstOrDefault(static l => l.Contains("DocRelay", StringComparison.Ordinal))));

    public void AssertStatus(HttpStatusCode expected, HttpResponseMessage response) =>
        Assert.True(expected == response.StatusCode, $"expected {expected}, got {response.StatusCode}\n{Errors()}");

    public Task<long> CountAsync(string sql, params object[] values) => Admin.ScalarAsync<long>(Db, sql, values);

    public async Task<long> ValidSessionsAsync(string email) => await CountAsync("""
        SELECT count(*) FROM identity.sessions s JOIN identity.users u ON u.id = s.user_id
        WHERE u.normalized_email = upper($1) AND s.revoked_at IS NULL AND s.expires_at > now()
          AND s.security_stamp_hash = sha256(convert_to(u.security_stamp, 'UTF8'))
        """, email);

    public Task<Guid> UserIdAsync(string email) => Admin.ScalarAsync<Guid>(Db, "SELECT id FROM identity.users WHERE normalized_email = upper($1)", email);

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    public static async Task<string?> CodeOfAsync(HttpResponseMessage response) =>
        (await JsonAsync(response)).TryGetProperty("code", out var code) ? code.GetString() : null;

    public static string? SetCookie(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) ? values.FirstOrDefault(v => v.StartsWith(name + "=", StringComparison.Ordinal)) : null;

    public static byte[] Base32Decode(string text)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in text)
        {
            buffer = (buffer << 5) | alphabet.IndexOf(c, StringComparison.Ordinal);
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }

        return [.. bytes];
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var replica in _replicas)
        {
            await replica.DisposeAsync();
        }

        await Host.DisposeAsync();
        await Sessions.DisposeAsync();
    }

    internal sealed record Enrolled(string Email, SessionBrowser Browser, byte[] Secret, IReadOnlyList<string> RecoveryCodes);
}
