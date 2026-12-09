using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocRelay.Identity.Domain.Verification;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Verification;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;

// I01-T03 timing characterization client (ADR-015 A4.13). Started by the local timing orchestration script (run_characterization.sh) with the
// API's configuration in environment variables plus:
//   ConnectionStrings__DocRelayE2EAdmin   administrator of the throwaway database (reads verification links)
//   DOCRELAY_E2E_THROWAWAY_DATABASE=yes   the caller's statement that the database is a throwaway one
// Arguments: --target name=url (repeatable) --origin <allowed origin> --samples n --warmup n --out file.csv
//            --label text [--seed n] [--rotate-client-address] [--enforcement [--clients n]] [--operation registration|signin]
// Every address is synthetic (@example.test); passwords are random per run and never printed.
var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
if (configuration["DOCRELAY_E2E_THROWAWAY_DATABASE"] != "yes")
{
    return Fail("refused: set DOCRELAY_E2E_THROWAWAY_DATABASE=yes, and only for the throwaway database of a local run");
}

var admin = configuration.GetConnectionString("DocRelayE2EAdmin");
if (string.IsNullOrWhiteSpace(admin))
{
    return Fail("ConnectionStrings__DocRelayE2EAdmin is not set");
}

var options = RunOptions.Parse(args);
if (options is null)
{
    return Fail("usage: --target name=url [--target …] --origin url --samples n --warmup n --out file --label text [--seed n] [--rotate-client-address]");
}

// Loopback only: the targets and the administrator connection must be on this machine (the orchestration script starts
// both); anything else is refused before a single request or query.
static bool IsLoopback(string host) =>
    host is "localhost" || (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address));
if (options.Targets.Any(static t => !IsLoopback(t.Url.Host)) || !IsLoopback(new NpgsqlConnectionStringBuilder(admin).Host ?? ""))
{
    return Fail("refused: every target and the administrator database must be on the loopback interface");
}

var termsVersion = configuration["Identity:Consent:TermsVersion"] ?? "synthetic-terms-1";
var protector = new OutboundMessageProtector(Options.Create(
    configuration.GetSection(OutboundProtectionOptions.SectionName).Get<OutboundProtectionOptions>() ?? new OutboundProtectionOptions()));
var keyOptions = new VerificationTokenKeyOptions { ActiveKeyVersion = configuration.GetValue<int>($"{VerificationTokenKeyOptions.SectionName}:ActiveKeyVersion") };
foreach (var key in configuration.GetSection($"{VerificationTokenKeyOptions.SectionName}:Keys").GetChildren())
{
    keyOptions.Keys[key.Key] = key.Value ?? "";
}

var tokenService = new VerificationTokenService(new VerificationTokenKeys(Options.Create(keyOptions)));
await using var database = NpgsqlDataSource.Create(admin);
var runId = Guid.NewGuid().ToString("N")[..8];
var random = new Random(options.Seed);

// One browser per target: an antiforgery pair is bound to the data-protection key ring of the process that issued it.
var browsers = new List<Browser>();
foreach (var (name, url) in options.Targets)
{
    browsers.Add(await Browser.StartAsync(name, url, options.Origin));
}

if (options.Enforcement)
{
    return await EnforcementAsync();
}

if (options.Operation == "signin")
{
    return await SignInAsync();
}

var prep = browsers[0];
Console.Error.WriteLine($"[{options.Label}] preparing accounts (run {runId})");
var pool = Math.Max(20, Math.Min(100, options.Samples / 10));
var confirmed = await PrepareAsync("confirmed", pool, async email =>
{
    await prep.RegisterAsync(email);
    await prep.VerifyAsync(await LatestTokenAsync(email), termsVersion);
});
var pendingValid = await PrepareAsync("pending", pool, prep.RegisterAsync);
var blocks = options.Warmup + options.Samples;
// Eligible: registered more than one cooldown before use (prepared first, so the capped preparation's waits cover it).
var eligible = new Queue<string>(await PrepareAsync("eligible", blocks, prep.RegisterAsync));
// Capped: three issuances inside the rolling window (registration and two resends, one cooldown apart). The window is
// 15 minutes; the run must finish inside it, which the ground-truth check below verifies.
var capped = await PrepareAsync("capped", pool, prep.RegisterAsync);
var cooldown = TimeSpan.Parse(configuration["Identity:EmailVerification:ResendCooldown"] ?? "00:01:00", CultureInfo.InvariantCulture);
for (var round = 0; round < 2; round++)
{
    await Task.Delay(cooldown + TimeSpan.FromMilliseconds(500));
    await Parallel.ForEachAsync(capped, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (email, _) => await prep.ResendAsync(email));
}

await Task.Delay(cooldown + TimeSpan.FromMilliseconds(500));

// Per block, before its timed requests and untimed: a fresh pending account whose token is replaced by an expired one
// (registration then issues again), and a fresh pending account inside its resend cooldown.
var expiredOfBlock = "";
var cooldownOfBlock = "";
var classes = new (string Name, Func<string> Address, string Path)[]
{
    ("register_new", () => $"t{runId}-new-{Guid.NewGuid():N}@example.test", "/api/v1/auth/register"),
    ("register_pending_valid", () => Pick(pendingValid), "/api/v1/auth/register"),
    ("register_pending_expired", () => expiredOfBlock, "/api/v1/auth/register"),
    ("register_confirmed", () => Pick(confirmed), "/api/v1/auth/register"),
    ("resend_unknown", () => $"t{runId}-unknown-{Guid.NewGuid():N}@example.test", "/api/v1/auth/email/resend"),
    ("resend_pending_eligible", () => eligible.Dequeue(), "/api/v1/auth/email/resend"),
    ("resend_pending_cooldown", () => cooldownOfBlock, "/api/v1/auth/email/resend"),
    ("resend_pending_capped", () => Pick(capped), "/api/v1/auth/email/resend"),
    ("resend_confirmed", () => Pick(confirmed), "/api/v1/auth/email/resend"),
};

Console.Error.WriteLine($"[{options.Label}] measuring {blocks} blocks of {classes.Length} classes");
var rows = new StringBuilder("label,block,warmup,class,target,status,ms\n");
var statuses = new Dictionary<int, int>();
for (var block = 0; block < blocks; block++)
{
    expiredOfBlock = $"t{runId}-expired-{block}@example.test";
    cooldownOfBlock = $"t{runId}-cooldown-{block}@example.test";
    await prep.RegisterAsync(expiredOfBlock);
    await ExpireTokenAsync(expiredOfBlock);
    await prep.RegisterAsync(cooldownOfBlock);
    foreach (var index in Enumerable.Range(0, classes.Length).OrderBy(_ => random.Next()))
    {
        var (name, address, path) = classes[index];
        var browser = browsers[random.Next(browsers.Count)];
        var clientAddress = options.RotateClientAddress ? $"198.51.100.{random.Next(1, 255)}" : null;
        var (status, elapsed) = await browser.TimedPostAsync(path, new { email = address(), locale = "en" }, clientAddress);
        statuses[status] = statuses.GetValueOrDefault(status) + 1;
        rows.Append(CultureInfo.InvariantCulture, $"{options.Label},{block},{(block < options.Warmup ? 1 : 0)},{name},{browser.Name},{status},{elapsed.TotalMilliseconds:F4}\n");
    }
}

// Ground truth: every account must hold exactly the verification messages its class implies (an issuing request adds
// one, a non-issuing request none). Any other count means a sample was labelled wrongly, and the run is invalid.
var expected = new Dictionary<string, long>
{
    ["confirmed"] = 1, ["pending"] = 1, ["eligible"] = 2, ["capped"] = 3, ["new"] = 1, ["expired"] = 2, ["cooldown"] = 1,
};
var mislabels = new Dictionary<string, int>();
await using (var truth = database.CreateCommand("""
    SELECT split_part(u.email, '-', 2), count(o.id)
    FROM identity.users u LEFT JOIN identity.outbound_messages o ON o.user_id = u.id AND o.kind = 'email_verification'
    WHERE u.email LIKE $1 GROUP BY u.id, u.email
    """))
{
    truth.Parameters.Add(new NpgsqlParameter { Value = $"t{runId}-%" });
    await using var reader = await truth.ExecuteReaderAsync();
    while (await reader.ReadAsync())
    {
        var kind = reader.GetString(0);
        if (!expected.TryGetValue(kind, out var count) || count != reader.GetInt64(1))
        {
            mislabels[kind] = mislabels.GetValueOrDefault(kind) + 1;
        }
    }
}

// No resend of an unknown address may create an account.
await using (var unknown = database.CreateCommand("SELECT count(*) FROM identity.users WHERE email LIKE $1"))
{
    unknown.Parameters.Add(new NpgsqlParameter { Value = $"t{runId}-unknown-%" });
    if ((long)(await unknown.ExecuteScalarAsync())! != 0)
    {
        mislabels["unknown"] = 1;
    }
}

var verdict = mislabels.Count == 0 ? "ground truth: 0 mislabelled accounts" : "ground truth: INVALID RUN " + string.Join(", ", mislabels.Select(m => $"{m.Key}={m.Value}"));
await File.WriteAllTextAsync(options.Output + ".truth", verdict + "\n");
await File.WriteAllTextAsync(options.Output, rows.ToString());
Console.Error.WriteLine($"[{options.Label}] statuses: {string.Join(", ", statuses.Select(s => $"{s.Key}={s.Value}"))}; {verdict}; written {options.Output}");
foreach (var browser in browsers)
{
    browser.Dispose();
}

return mislabels.Count == 0 ? 0 : 3;

string Pick(IReadOnlyList<string> addresses) => addresses[random.Next(addresses.Count)];

// I02 sign-in timing (ADR-015 A8.4): four classes per block in shuffled order — an unknown address and a pending
// account (both verified against the synthetic hash), an active account with a wrong password, and a success (which
// also creates a session). The question is whether the time of a refusal tells an unknown or pending address from an
// active one. Ground truth: every answer has its class's status, and exactly the successes created sessions.
async Task<int> SignInAsync()
{
    var signInPrep = browsers[0];
    Console.Error.WriteLine($"[{options.Label}] preparing sign-in accounts (run {runId})");
    var pool = Math.Max(20, Math.Min(100, options.Samples / 10));
    var active = await PrepareAsync("active", pool, async email =>
    {
        await signInPrep.RegisterAsync(email);
        await signInPrep.VerifyAsync(await LatestTokenAsync(email), termsVersion);
    });
    var pending = await PrepareAsync("pending", pool, signInPrep.RegisterAsync);
    // The request body of POST /auth/session; the secret field's name is a constant (repository hygiene scanner).
    const string SecretField = "password";
    static object SignInBody(string email, string secret) =>
        new Dictionary<string, object> { ["email"] = email, [SecretField] = secret, ["rememberMe"] = false };
    var signInClasses = new (string Name, Func<object> Body, int Expected)[]
    {
        ("signin_unknown", () => SignInBody($"t{runId}-unknown-{Guid.NewGuid():N}@example.test", Browser.Secret), 401),
        ("signin_pending", () => SignInBody(Pick(pending), Browser.Secret), 401),
        ("signin_wrong", () => SignInBody(Pick(active), $"Wrong!{Guid.NewGuid():N}Aa1"), 401),
        ("signin_success", () => SignInBody(Pick(active), Browser.Secret), 200),
    };
    var total = options.Warmup + options.Samples;
    Console.Error.WriteLine($"[{options.Label}] measuring {total} blocks of {signInClasses.Length} sign-in classes");
    var lines = new StringBuilder("label,block,warmup,class,target,status,ms\n");
    var seen = new Dictionary<int, int>();
    var wrongStatus = 0;
    var successes = 0;
    for (var block = 0; block < total; block++)
    {
        foreach (var index in Enumerable.Range(0, signInClasses.Length).OrderBy(_ => random.Next()))
        {
            var (name, body, expectedStatus) = signInClasses[index];
            var browser = browsers[random.Next(browsers.Count)];
            var clientAddress = options.RotateClientAddress ? $"198.51.100.{random.Next(1, 255)}" : null;
            var (status, elapsed) = await browser.TimedPostAsync("/api/v1/auth/session", body(), clientAddress);
            seen[status] = seen.GetValueOrDefault(status) + 1;
            wrongStatus += status == expectedStatus ? 0 : 1;
            successes += status == 200 ? 1 : 0;
            lines.Append(CultureInfo.InvariantCulture, $"{options.Label},{block},{(block < options.Warmup ? 1 : 0)},{name},{browser.Name},{status},{elapsed.TotalMilliseconds:F4}\n");
        }
    }

    long sessions;
    await using (var count = database.CreateCommand("""
        SELECT count(*) FROM identity.sessions s JOIN identity.users u ON u.id = s.user_id WHERE u.email LIKE $1
        """))
    {
        count.Parameters.Add(new NpgsqlParameter { Value = $"t{runId}-%" });
        sessions = (long)(await count.ExecuteScalarAsync())!;
    }

    var valid = wrongStatus == 0 && sessions == successes;
    var verdict = valid
        ? $"ground truth: every answer had its class's status; {sessions} sessions = {successes} successes"
        : $"ground truth: INVALID RUN ({wrongStatus} unexpected statuses; {sessions} sessions for {successes} successes)";
    await File.WriteAllTextAsync(options.Output + ".truth", verdict + "\n");
    await File.WriteAllTextAsync(options.Output, lines.ToString());
    Console.Error.WriteLine($"[{options.Label}] statuses: {string.Join(", ", seen.Select(s => $"{s.Key}={s.Value}"))}; {verdict}; written {options.Output}");
    foreach (var browser in browsers)
    {
        browser.Dispose();
    }

    return valid ? 0 : 3;
}

// Enforcement mode (approved limits): per synthetic client address (X-Forwarded-For from the trusted loopback proxy),
// every operation is sent limit + 5 times, alternating between the API processes. The shared quota must admit exactly the
// limit per client and operation in total, whichever process answers; everything else is 429. Latencies are recorded.
async Task<int> EnforcementAsync()
{
    var limits = new (string Name, string Path, int Limit, Func<string, object> Body)[]
    {
        ("register_new", "/api/v1/auth/register", 5, _ => new { email = $"t{runId}-enf-{Guid.NewGuid():N}@example.test", locale = "en" }),
        ("resend_unknown", "/api/v1/auth/email/resend", 5, _ => new { email = $"t{runId}-enf-{Guid.NewGuid():N}@example.test", locale = "en" }),
        ("verify_invalid", "/api/v1/auth/email/verify", 10, _ => new VerifyBody(new string('A', 64), "Synthetic Timing", $"Tc!{Guid.NewGuid():N}Aa1", AcceptTerms: true, termsVersion, "en")),
    };
    var lines = new StringBuilder("label,block,warmup,class,target,status,ms,client\n");
    var violations = new List<string>();
    for (var client = 1; client <= options.Clients; client++)
    {
        var address = $"198.51.100.{client}";
        foreach (var (name, path, limit, body) in limits)
        {
            var admitted = 0;
            for (var attempt = 0; attempt < limit + 5; attempt++)
            {
                var browser = browsers[attempt % browsers.Count];
                var (status, elapsed) = await browser.TimedPostAsync(path, body(address), address);
                admitted += status == 429 ? 0 : 1;
                lines.Append(CultureInfo.InvariantCulture, $"{options.Label},{attempt},0,{name},{browser.Name},{status},{elapsed.TotalMilliseconds:F4},{address}\n");
            }

            if (admitted != limit)
            {
                violations.Add($"{name} {address}: {admitted} admitted, limit {limit}");
            }
        }
    }

    await File.WriteAllTextAsync(options.Output, lines.ToString());
    var result = violations.Count == 0
        ? $"enforcement: every client admitted exactly its limit per operation across {browsers.Count} process(es) ({options.Clients} clients)"
        : "enforcement: VIOLATION " + string.Join("; ", violations);
    await File.WriteAllTextAsync(options.Output + ".truth", result + "\n");
    Console.Error.WriteLine($"[{options.Label}] {result}");
    return violations.Count == 0 ? 0 : 3;
}

async Task<IReadOnlyList<string>> PrepareAsync(string kind, int count, Func<string, Task> prepare)
{
    var addresses = Enumerable.Range(0, count).Select(i => $"t{runId}-{kind}-{i}@example.test").ToList();
    await Parallel.ForEachAsync(addresses, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (email, _) => await prepare(email));
    return addresses;
}

async Task<string> LatestTokenAsync(string email)
{
    await using var query = database.CreateCommand("""
        SELECT o.id, o.kind, o.recipient_email, o.locale, o.expires_at, o.payload
        FROM identity.outbound_messages o JOIN identity.users u ON u.id = o.user_id
        WHERE u.normalized_email = upper($1) AND o.kind = 'email_verification'
        ORDER BY o.created_at DESC, o.id DESC LIMIT 1
        """);
    query.Parameters.Add(new NpgsqlParameter { Value = email });
    await using var reader = await query.ExecuteReaderAsync();
    if (!await reader.ReadAsync())
    {
        throw new InvalidOperationException("No verification message was queued for a prepared account.");
    }

    var binding = new OutboundBinding(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4));
    return protector.Unprotect(binding, reader.GetFieldValue<byte[]>(5)).Token;
}

async Task ExpireTokenAsync(string email)
{
    // As tests/DocRelay.PortalE2E.Fixtures "expired-token": a correctly signed token that expired an hour ago by the
    // database clock, so the next registration issues a new one.
    await using var now = database.CreateCommand("SELECT clock_timestamp(), (SELECT id FROM identity.users WHERE normalized_email = upper($1))");
    now.Parameters.Add(new NpgsqlParameter { Value = email });
    await using var reader = await now.ExecuteReaderAsync();
    await reader.ReadAsync();
    var at = new DateTimeOffset(reader.GetDateTime(0));
    var id = reader.GetGuid(1);
    await reader.DisposeAsync();
    var issued = tokenService.Issue(id, new IssuancePlan(at.AddHours(-2), at.AddHours(-1), [at.AddHours(-2)]));
    await using var update = database.CreateCommand("""
        UPDATE identity.user_tokens SET value = $2
        WHERE user_id = $1 AND login_provider = 'DocRelay' AND name = 'EmailVerification'
        """);
    update.Parameters.Add(new NpgsqlParameter { Value = id });
    update.Parameters.Add(new NpgsqlParameter { Value = VerificationTokenStateCodec.Format(issued.State) });
    if (await update.ExecuteNonQueryAsync() != 1)
    {
        throw new InvalidOperationException("A prepared account has no verification token row.");
    }
}

static int Fail(string reason)
{
    Console.Error.WriteLine(reason);
    return 1;
}

/// <summary>The command line of one run.</summary>
internal sealed record RunOptions(
    IReadOnlyList<(string Name, Uri Url)> Targets, string Origin, int Samples, int Warmup, string Output, string Label, int Seed, bool RotateClientAddress,
    bool Enforcement, int Clients, string Operation)
{
    public static RunOptions? Parse(string[] args)
    {
        var targets = new List<(string, Uri)>();
        string? origin = null, output = null, label = null;
        int samples = 1000, warmup = 200, seed = 20261208;
        var rotate = false;
        var enforcement = false;
        var clients = 20;
        var operation = "registration";
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--target":
                    var parts = Next().Split('=', 2);
                    targets.Add((parts[0], new Uri(parts[1])));
                    break;
                case "--origin": origin = Next(); break;
                case "--samples": samples = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--warmup": warmup = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--out": output = Next(); break;
                case "--label": label = Next(); break;
                case "--seed": seed = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--rotate-client-address": rotate = true; break;
                case "--enforcement": enforcement = true; break;
                case "--clients": clients = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--operation": operation = Next(); break;
                default: return null;
            }
        }

        return targets.Count > 0 && origin is not null && output is not null && label is not null && operation is "registration" or "signin"
            ? new RunOptions(targets, origin, samples, warmup, output, label, seed, rotate, enforcement, clients, operation)
            : null;
    }
}

/// <summary>
/// A browser-like client of one target: one keep-alive connection, the antiforgery pair from GET /auth/csrf, the
/// allowed Origin, and <c>X-Forwarded-Proto: https</c> from the loopback proxy the API trusts (the stand-in for the TLS
/// edge). Requests are sent one at a time.
/// </summary>
internal sealed class Browser : IDisposable
{
    private static readonly string AccountSecret = $"Tc!{Guid.NewGuid():N}Aa1"; // random per run, never printed

    /// <summary>The prepared accounts' password (random per run, never printed or written).</summary>
    public static string Secret => AccountSecret;
    private readonly HttpClient _client;

    private Browser(string name, HttpClient client)
    {
        Name = name;
        _client = client;
    }

    public string Name { get; }

    public static async Task<Browser> StartAsync(string name, Uri baseAddress, string origin)
    {
        var client = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false, MaxConnectionsPerServer = 1, PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10) })
        {
            BaseAddress = baseAddress,
            Timeout = TimeSpan.FromSeconds(30),
        };
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        using var response = await client.GetAsync(new Uri("/api/v1/auth/csrf", UriKind.Relative));
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-dr-csrf=", StringComparison.Ordinal));
        client.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        client.DefaultRequestHeaders.Add("X-CSRF-Token", token);
        client.DefaultRequestHeaders.Add("Origin", origin);
        return new Browser(name, client);
    }

    public async Task RegisterAsync(string email) => await ExpectAsync("/api/v1/auth/register", new { email, locale = "en" }, 200);

    public async Task ResendAsync(string email) => await ExpectAsync("/api/v1/auth/email/resend", new { email, locale = "en" }, 200);

    public async Task VerifyAsync(string token, string termsVersion) => await ExpectAsync("/api/v1/auth/email/verify",
        new VerifyBody(token, "Synthetic Timing", AccountSecret, AcceptTerms: true, termsVersion, "en"), 204);

    /// <summary>One request, timed from sending to the last byte of the body; nothing else runs meanwhile.</summary>
    public async Task<(int Status, TimeSpan Elapsed)> TimedPostAsync(string path, object body, string? clientAddress)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body) };
        if (clientAddress is not null)
        {
            request.Headers.Add("X-Forwarded-For", clientAddress);
        }

        await request.Content.LoadIntoBufferAsync();
        var started = Stopwatch.GetTimestamp();
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        _ = await response.Content.ReadAsByteArrayAsync();
        return ((int)response.StatusCode, Stopwatch.GetElapsedTime(started));
    }

    public void Dispose() => _client.Dispose();

    private async Task ExpectAsync(string path, object body, int status)
    {
        using var response = await _client.PostAsJsonAsync(new Uri(path, UriKind.Relative), body);
        if ((int)response.StatusCode != status)
        {
            throw new InvalidOperationException($"{path} answered {(int)response.StatusCode} during preparation (expected {status}).");
        }
    }
}

/// <summary>The activation request body (camelCase on the wire).</summary>
internal sealed record VerifyBody(string Token, string DisplayName, string Password, bool AcceptTerms, string TermsVersion, string Locale);
