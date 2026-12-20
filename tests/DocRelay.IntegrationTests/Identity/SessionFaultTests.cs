using System.Net;
using DocRelay.Identity.Application.Sessions;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// I02 fault seams on the real pipeline (design note T2, T12, and the "garbage never reaches the database" contract row):
/// the production services are decorated after composition; everything else is real.
/// </summary>
public sealed class SessionFaultTests(PostgresFixture fixture) : IAsyncLifetime
{
    private SessionTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await SessionTestKit.CreateAsync(fixture, nameof(SessionFaultTests));

    public async ValueTask DisposeAsync() => await _kit.DisposeAsync();

    private static Action<IServiceCollection> Decorate<TService, TDecorator>()
        where TService : class
        where TDecorator : class, TService =>
        services =>
        {
            var original = services.Last(d => d.ServiceType == typeof(TService));
            services.Replace(ServiceDescriptor.Scoped<TService>(sp => (TService)ActivatorUtilities.CreateInstance(sp, typeof(TDecorator),
                ActivatorUtilities.CreateInstance(sp, original.ImplementationType!))));
        };

    [Fact]
    public async Task T2_a_fault_after_staging_the_session_rolls_back_and_sets_no_cookie()
    {
        await using var setup = await _kit.StartAsync();
        var email = await _kit.ActivatedAccountAsync(setup);
        await using var host = await _kit.StartAsync(afterComposition: Decorate<ISessionStore, FailingAfterCreateStore>());
        var browser = await SessionBrowser.OpenAsync(host);

        using var response = await browser.SignInAsync(email);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.False(response.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith(SessionBrowser.SessionCookieName, StringComparison.Ordinal)));
        Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM identity.sessions"));
    }

    [Fact]
    public async Task T12_a_stamp_change_between_verification_and_insert_leaves_the_new_session_unusable()
    {
        await using var setup = await _kit.StartAsync();
        var email = await _kit.ActivatedAccountAsync(setup);
        StampRotatingCredentialStore.Db = _kit.Db;
        await using var host = await _kit.StartAsync(afterComposition: Decorate<ICredentialStore, StampRotatingCredentialStore>());
        var browser = await SessionBrowser.OpenAsync(host);

        using var signIn = await browser.SignInAsync(email);
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode); // the session was created from the earlier snapshot

        using var state = await browser.SendAsync(HttpMethod.Get, "/auth/session", null, withCsrf: false);
        Assert.Equal(HttpStatusCode.Unauthorized, state.StatusCode);
    }

    [Fact]
    public async Task Garbage_and_forged_cookies_never_reach_the_database()
    {
        CountingValidator.Calls = 0;
        await using var host = await _kit.StartAsync(afterComposition: Decorate<ISessionValidator, CountingValidator>());
        var browser = await SessionBrowser.OpenAsync(host);
        foreach (var value in new[] { "x", new string('A', 500), "CfDJ8" + new string('b', 120) })
        {
            browser.SetCookie(SessionBrowser.SessionCookieName, value);
            using var response = await browser.SendAsync(HttpMethod.Get, "/auth/session", null, withCsrf: false);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        Assert.Equal(0, CountingValidator.Calls);
    }

    private sealed class FailingAfterCreateStore(ISessionStore inner) : ISessionStore
    {
        public async Task<CreatedSession> CreateAsync(Guid accountId, string securityStamp, bool persistent, Guid? replacedSessionId, CancellationToken cancellationToken)
        {
            _ = await inner.CreateAsync(accountId, securityStamp, persistent, replacedSessionId, cancellationToken);
            throw new InvalidOperationException("simulated fault after staging the session row");
        }

        public Task<bool> RevokeAsync(Guid sessionId, DateTimeOffset? revokedAt, CancellationToken cancellationToken) => inner.RevokeAsync(sessionId, revokedAt, cancellationToken);

        public Task<CreatedSession?> ReplaceAsync(Guid currentSessionId, Guid accountId, string securityStamp, DateTimeOffset now, TimeSpan minimumRemaining,
            CancellationToken cancellationToken) => inner.ReplaceAsync(currentSessionId, accountId, securityStamp, now, minimumRemaining, cancellationToken);
    }

    private sealed class StampRotatingCredentialStore(ICredentialStore inner) : ICredentialStore
    {
        public static IsolatedDatabase? Db { get; set; }

        public string NormalizeEmail(string email) => inner.NormalizeEmail(email);

        public async Task<StoredCredential?> FindAsync(string normalizedEmail, CancellationToken cancellationToken)
        {
            var credential = await inner.FindAsync(normalizedEmail, cancellationToken);
            await Admin.ExecAsync(Db!, "UPDATE identity.users SET security_stamp = 'ROTATED-DURING-SIGN-IN' WHERE normalized_email = $1", normalizedEmail);
            return credential;
        }
    }

    private sealed class CountingValidator(ISessionValidator inner) : ISessionValidator
    {
        public static int Calls;

        public Task<ValidatedSession?> ValidateAsync(string handle, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return inner.ValidateAsync(handle, cancellationToken);
        }
    }
}
