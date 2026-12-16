using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DocRelay.IntegrationTests.Api.BodyLimit;

/// <summary>
/// SEC-BOOTSTRAP-01 test kit (design §12, §17.6, §17.9). Oracles: an outermost recorder of the server's status, the bytes
/// the application read from the request body (a counting wrapper installed before anything else reads), the connection
/// id and the effective body-size limit at the end of the request; a counting dispatcher (validation and handler reached);
/// and database snapshots of every Identity table a bootstrap request can write. All bodies and addresses are synthetic.
/// </summary>
internal static class BodyLimitKit
{
    /// <summary>The approved limit (OD-B-1). Deliberately a literal: the reviewed value, not the production constant.</summary>
    public const long Limit = 8_192;

    /// <summary>The approved G1 event id (§17.6: BuildingBlocks range).</summary>
    public const int GuardEventId = 42103;

    public const string ProbeHeader = "X-Test-Body-Probe";

    /// <summary>Test-only pre-routing seams of the Kestrel host (T-B27 – T-B29, T-B31).</summary>
    public const string SeamHeader = "X-Test-Body-Seam";

    public const string RemoveFeature = "remove-feature";

    public const string ReadOneByte = "read-one-byte";

    public const string LowerThenRead = "lower-then-read";

    /// <summary>The effective limit set by <see cref="LowerThenRead"/> before the body becomes read-only (T-B29).</summary>
    public const long LoweredLimit = 4_096;

    private static int _peer;

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A peer address no other request of this test run uses, so per-client limits never answer first.</summary>
    public static string NextPeer()
    {
        var n = Interlocked.Increment(ref _peer);
        return $"198.19.{(n >> 8) & 0xFF}.{n & 0xFF}";
    }

    public static void Report(string line)
    {
        TestContext.Current.SendDiagnosticMessage("SEC-BOOTSTRAP-01 " + line);
        TestContext.Current.TestOutputHelper?.WriteLine("SEC-BOOTSTRAP-01 " + line);
    }

    // ---------- the four guarded routes ----------

    public sealed record Route(string Name, string Path, string Operation, HttpStatusCode LegitStatus)
    {
        public override string ToString() => Name;
    }

    public static readonly Route Register = new("register", "/api/v1/auth/register", "register", HttpStatusCode.OK);

    public static readonly Route Resend = new("resend", "/api/v1/auth/email/resend", "resend_verification", HttpStatusCode.OK);

    /// <summary>A well-formed activation with a synthetic token that was never issued: processed, then refused (400).</summary>
    public static readonly Route Verify = new("verify", "/api/v1/auth/email/verify", "verify_email", HttpStatusCode.BadRequest);

    /// <summary>Sign-in for an account that does not exist: validated, then refused (401).</summary>
    public static readonly Route SignIn = new("session", "/api/v1/auth/session", "sign_in", HttpStatusCode.Unauthorized);

    public static IReadOnlyList<Route> Routes { get; } = [Register, Resend, Verify, SignIn];

    public static TheoryData<string> RouteNames() => [.. Routes.Select(static r => r.Name)];

    public static Route ByName(string name) => Routes.Single(r => r.Name == name);

    // ---------- bodies ----------

    /// <summary>The opening of a large JSON body whose first member is one the route binds (so binding cannot stop early).</summary>
    public static string Opening(Route route) => route.Name == "verify" ? "{\"token\":\"" : "{\"email\":\"";

    public static string NewEmail(string label = "b") => $"secboot-{label}-{Guid.NewGuid():N}@example.test";

    /// <summary>A compact body the portal could send; the route's normal outcome is <see cref="Route.LegitStatus"/>.</summary>
    public static string Legit(Route route, string? email = null) => route.Name switch
    {
        "register" or "resend" => Json(new Dictionary<string, object?> { ["email"] = email ?? NewEmail(route.Name), ["locale"] = "en" }),
        "verify" => Json(new Dictionary<string, object?>
        {
            ["token"] = "synthetic-never-issued-token-" + Guid.NewGuid().ToString("N"),
            ["displayName"] = "Synthetic Owner",
            ["password"] = "synthetic owner password",
            ["acceptTerms"] = true,
            ["termsVersion"] = IdentityHarness.TermsVersion,
            ["locale"] = "en",
        }),
        "session" => Json(new Dictionary<string, object?>
        {
            ["email"] = email ?? NewEmail(route.Name), ["password"] = "synthetic sign-in password", ["rememberMe"] = true,
        }),
        _ => throw new ArgumentOutOfRangeException(nameof(route)),
    };

    /// <summary>A body that binds but fails validation (O2: it consumes a permit).</summary>
    public static string Invalid(Route route) => route.Name switch
    {
        "register" or "resend" => """{"email":"not-an-address","locale":"en"}""",
        "verify" => """{"token":"","displayName":"","password":"","acceptTerms":false,"termsVersion":"","locale":"xx"}""",
        "session" => """{"email":"not-an-address","password":"","rememberMe":false}""",
        _ => throw new ArgumentOutOfRangeException(nameof(route)),
    };

    /// <summary>
    /// §6, re-derived: the largest body a legitimate client can send that passes validation, every string unit escaped
    /// as <c>\uXXXX</c>, every optional member present, the longer boolean literal where either is valid.
    /// </summary>
    public static string WorstCase(Route route)
    {
        static string E(string value) => string.Concat(value.Select(static c => $"\\u{(int)c:x4}"));
        var email = MaximalEmail();
        return route.Name switch
        {
            "register" or "resend" => $"{{\"email\":\"{E(email)}\",\"locale\":\"{E("en")}\"}}",
            "session" => $"{{\"email\":\"{E(email)}\",\"password\":\"{E(new string('p', 128))}\",\"rememberMe\":false}}",
            // acceptTerms must be true; marketingConsent false still carries a (then unvalidated) 40-unit version.
            "verify" => $"{{\"token\":\"{E(new string('t', 512))}\",\"displayName\":\"{E(new string('d', 120))}\"," +
                        $"\"password\":\"{E(new string('p', 128))}\",\"acceptTerms\":true,\"termsVersion\":\"{E(new string('v', 40))}\"," +
                        $"\"locale\":\"{E("en")}\",\"marketingConsent\":false,\"marketingConsentVersion\":\"{E(new string('m', 40))}\"}}",
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };
    }

    /// <summary>The exact worst-case sizes (§6 re-derived; VerifyEmail 5 198, one byte under the design's conservative 5 199).</summary>
    public static long WorstCaseBytes(Route route) => route.Name switch
    {
        "register" or "resend" => 1_560,
        "session" => 2_337,
        "verify" => 5_198,
        _ => throw new ArgumentOutOfRangeException(nameof(route)),
    };

    /// <summary>A 254-unit ASCII address (64-unit local part) that the account validator accepts; unique per call.</summary>
    public static string MaximalEmail()
    {
        var local = "w" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20)) + new string('w', 23); // 1 + 40 + 23 = 64
        var domain = new string('a', 63) + "." + new string('b', 63) + "." + new string('c', 56) + ".test";   // 189
        return local + "@" + domain;
    }

    /// <summary><paramref name="body"/> with whitespace inserted after its opening brace up to exactly <paramref name="total"/> bytes.</summary>
    public static string PadTo(string body, long total)
    {
        var length = Encoding.UTF8.GetByteCount(body);
        Assert.True(total >= length, $"cannot pad a {length}-byte body to {total}");
        return "{" + new string(' ', (int)(total - length)) + body[1..];
    }

    private static string Json(Dictionary<string, object?> members) => JsonSerializer.Serialize(members);

    public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    // ---------- results ----------

    public sealed record ProblemView(HttpStatusCode Status, string? Code, string? Title, string? Type, string? ContentLanguage, string? CacheControl,
        string? ContentType, string Body);

    public static async Task<ProblemView> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        string? code = null, title = null, type = null;
        if (response.Content.Headers.ContentType?.MediaType == "application/problem+json")
        {
            using var problem = JsonDocument.Parse(body);
            code = problem.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
            title = problem.RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;
            type = problem.RootElement.TryGetProperty("type", out var y) ? y.GetString() : null;
        }

        return new ProblemView(response.StatusCode, code, title, type, response.Content.Headers.ContentLanguage.SingleOrDefault(),
            response.Headers.CacheControl?.ToString(), response.Content.Headers.ContentType?.MediaType, body);
    }
}

/// <summary>
/// A synthetic request body written as separate writes (with chunked transfer, one chunk per write), counting the bytes the
/// server accepted. It can declare a length different from what it sends, stall after its first write, wait for a barrier,
/// or cancel its own request. When the server stops consuming, the sender stops and records how far it got.
/// </summary>
internal sealed class PiecesBody : HttpContent
{
    private readonly IReadOnlyList<(byte[] Unit, long Repeat)> _pieces;
    private readonly bool _chunked;
    private readonly long? _declared;
    private readonly TaskCompletionSource<long> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _written;

    public PiecesBody(IReadOnlyList<(byte[] Unit, long Repeat)> pieces, bool chunked = false, long? declared = null, string mediaType = "application/json")
    {
        _pieces = pieces;
        _chunked = chunked;
        _declared = declared;
        Length = pieces.Sum(static p => p.Unit.LongLength * p.Repeat);
        Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
    }

    public long Length { get; }

    public IReadOnlyList<(byte[] Unit, long Repeat)> Pieces => _pieces;

    public bool Chunked => _chunked;

    public long? Declared => _declared;

    public TimeSpan? StallAfterFirst { get; init; }

    /// <summary>Signalled after the first write; the rest waits for <see cref="Release"/>.</summary>
    public TaskCompletionSource? FirstWritten { get; init; }

    public Task? Release { get; init; }

    public CancellationTokenSource? CancelAfterFirst { get; init; }

    public long Written => Interlocked.Read(ref _written);

    public Task<long> ConsumedAsync() => _done.Task.WaitAsync(TimeSpan.FromSeconds(60), BodyLimitKit.Ct);

    /// <summary>One write of a whole text.</summary>
    public static PiecesBody Of(string json, bool chunked = false, string mediaType = "application/json") =>
        new([(BodyLimitKit.Utf8(json), 1)], chunked, mediaType: mediaType);

    /// <summary>A text split into <paramref name="writes"/> writes of (nearly) equal size.</summary>
    public static PiecesBody Split(string json, int writes)
    {
        var bytes = BodyLimitKit.Utf8(json);
        var size = (bytes.Length + writes - 1) / writes;
        return new([.. bytes.Chunk(size).Select(static c => (c, 1L))], chunked: true);
    }

    /// <summary>A large JSON value: <paramref name="prefix"/>, <paramref name="filler"/> bytes of 'a' in 64 KiB writes, <paramref name="suffix"/>.</summary>
    public static PiecesBody Large(string prefix, long filler, string suffix, bool chunked = false, long? declared = null, string mediaType = "application/json")
    {
        const int Unit = 64 * 1024;
        var pieces = new List<(byte[], long)> { (BodyLimitKit.Utf8(prefix), 1) };
        if (filler / Unit > 0)
        {
            pieces.Add((Enumerable.Repeat((byte)'a', Unit).ToArray(), filler / Unit));
        }

        if (filler % Unit > 0)
        {
            pieces.Add((Enumerable.Repeat((byte)'a', (int)(filler % Unit)).ToArray(), 1));
        }

        pieces.Add((BodyLimitKit.Utf8(suffix), 1));
        return new PiecesBody(pieces, chunked, declared, mediaType);
    }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        var first = true;
        try
        {
            foreach (var (unit, repeat) in _pieces)
            {
                for (long r = 0; r < repeat; r++)
                {
                    await stream.WriteAsync(unit);
                    await stream.FlushAsync();
                    Interlocked.Add(ref _written, unit.Length);
                    if (first)
                    {
                        first = false;
                        FirstWritten?.TrySetResult();
                        if (Release is not null)
                        {
                            await Release;
                        }

                        if (StallAfterFirst is { } stall)
                        {
                            await Task.Delay(stall);
                        }

                        if (CancelAfterFirst is not null)
                        {
                            await CancelAfterFirst.CancelAsync();
                        }
                    }
                }
            }
        }
        catch (Exception e) when (e is ObjectDisposedException or IOException or OperationCanceledException or InvalidOperationException
                                      or HttpRequestException)
        {
            // The server stopped consuming (or the request was cancelled): the measurement ends here.
        }
        finally
        {
            FirstWritten?.TrySetResult();
            _done.TrySetResult(Written);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _declared ?? Length;
        return !_chunked;
    }
}

/// <summary>What the server did with one probed request.</summary>
internal readonly record struct BodyServerSide(int Status, long AppRead, string? Endpoint, string ConnectionId, long? EffectiveLimit, bool FeaturePresent,
    long FinishedAt);

internal sealed class BodyRecorder
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<BodyServerSide>> _results = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _closed = new(StringComparer.Ordinal);

    public void Record(string id, BodyServerSide result) => Slot(id).TrySetResult(result);

    public Task<BodyServerSide> WaitAsync(string id) => Slot(id).Task.WaitAsync(TimeSpan.FromSeconds(60), BodyLimitKit.Ct);

    /// <summary>
    /// Records a closed connection: the server's HTTP processing of it ended and its transport closed (Kestrel's
    /// <c>ConnectionContext.ConnectionClosed</c>). <paramref name="serverInitiated"/>: the server ended it before it had
    /// observed any end (FIN or reset) from the client. Only the Kestrel host installs the connection recorder that calls it.
    /// </summary>
    public void RecordClosed(string connectionId, bool serverInitiated) => Closed(connectionId).TrySetResult(serverInitiated);

    /// <summary>
    /// Waits (bounded; no sleep) for <paramref name="connectionId"/> to close. Null when it did not close within
    /// <paramref name="bound"/>; otherwise whether the server initiated the close.
    /// </summary>
    public async Task<bool?> ClosedWithinAsync(string connectionId, TimeSpan bound)
    {
        try
        {
            return await Closed(connectionId).Task.WaitAsync(bound, BodyLimitKit.Ct);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private TaskCompletionSource<BodyServerSide> Slot(string id) =>
        _results.GetOrAdd(id, static _ => new TaskCompletionSource<BodyServerSide>(TaskCreationOptions.RunContinuationsAsynchronously));

    private TaskCompletionSource<bool> Closed(string connectionId) =>
        _closed.GetOrAdd(connectionId, static _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
}

/// <summary>
/// The server's view of one connection's input: whether the server observed the client's end of it (FIN: a completed read;
/// reset: <see cref="Microsoft.AspNetCore.Connections.ConnectionResetException"/>). Everything else passes through unchanged.
/// </summary>
internal sealed class ClientEndObservingReader(System.IO.Pipelines.PipeReader inner) : System.IO.Pipelines.PipeReader
{
    private volatile bool _observed;

    public bool ClientEndObserved => _observed;

    public override async ValueTask<System.IO.Pipelines.ReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return Observe(await inner.ReadAsync(cancellationToken));
        }
        catch (Microsoft.AspNetCore.Connections.ConnectionResetException)
        {
            _observed = true;
            throw;
        }
    }

    public override bool TryRead(out System.IO.Pipelines.ReadResult result)
    {
        try
        {
            if (!inner.TryRead(out result))
            {
                return false;
            }

            Observe(result);
            return true;
        }
        catch (Microsoft.AspNetCore.Connections.ConnectionResetException)
        {
            _observed = true;
            throw;
        }
    }

    public override void AdvanceTo(SequencePosition consumed) => inner.AdvanceTo(consumed);

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => inner.AdvanceTo(consumed, examined);

    public override void CancelPendingRead() => inner.CancelPendingRead();

    public override void Complete(Exception? exception = null) => inner.Complete(exception);

    public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);

    private System.IO.Pipelines.ReadResult Observe(System.IO.Pipelines.ReadResult result)
    {
        if (result.IsCompleted)
        {
            _observed = true;
        }

        return result;
    }
}

internal sealed class DuplexPipe(System.IO.Pipelines.PipeReader input, System.IO.Pipelines.PipeWriter output) : System.IO.Pipelines.IDuplexPipe
{
    public System.IO.Pipelines.PipeReader Input => input;

    public System.IO.Pipelines.PipeWriter Output => output;
}

/// <summary>
/// Outermost: wraps the request body in a counting stream before anything else can read it, then records the outcome at the
/// very end of the request (after the production pipeline, before the server's own draining, which bypasses the wrapper).
/// </summary>
internal sealed class BodyRecorderStartupFilter(BodyRecorder recorder) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            var id = context.Request.Headers[BodyLimitKit.ProbeHeader].ToString();
            if (id.Length == 0)
            {
                await nextMiddleware(context);
                return;
            }

            var counting = new ReadCountingStream(context.Request.Body);
            context.Request.Body = counting;
            int? thrown = null;
            try
            {
                await nextMiddleware(context);
            }
            catch (BadHttpRequestException e)
            {
                thrown = e.StatusCode; // escaped the pipeline (a pre-routing read): the server answers with this status
                throw;
            }
            finally
            {
                var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                recorder.Record(id, new BodyServerSide(thrown ?? context.Response.StatusCode, counting.BytesRead, context.GetEndpoint()?.DisplayName,
                    context.Connection.Id, feature?.MaxRequestBodySize, feature is not null, System.Diagnostics.Stopwatch.GetTimestamp()));
            }
        });
        next(app);
    };
}

/// <summary>Counts the bytes read through it (by the application: the server's own draining bypasses it).</summary>
internal sealed class ReadCountingStream(Stream inner) : Stream
{
    private long _read;

    public long BytesRead => Interlocked.Read(ref _read);

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Count(await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Count(await inner.ReadAsync(buffer, cancellationToken));

    private int Count(int n)
    {
        Interlocked.Add(ref _read, n);
        return n;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// Test-only pre-routing seams (Kestrel host only), selected per request by <see cref="BodyLimitKit.SeamHeader"/>: remove
/// the server's size feature (T-B27), read one byte before routing so the feature is read-only at the host-wide value
/// (T-B28), or lower the limit to <see cref="BodyLimitKit.LoweredLimit"/> and then read one byte (T-B29).
/// </summary>
internal sealed class BodySeamStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            var seam = context.Request.Headers[BodyLimitKit.SeamHeader].ToString();
            context.Request.Headers.Remove(BodyLimitKit.SeamHeader);
            switch (seam)
            {
                case "":
                    break;
                case BodyLimitKit.RemoveFeature:
                    context.Features.Set<IHttpMaxRequestBodySizeFeature>(null);
                    break;
                case BodyLimitKit.ReadOneByte:
                    _ = await context.Request.Body.ReadAsync(new byte[1], context.RequestAborted);
                    break;
                case BodyLimitKit.LowerThenRead:
                    context.Features.GetRequiredFeature<IHttpMaxRequestBodySizeFeature>().MaxRequestBodySize = BodyLimitKit.LoweredLimit;
                    _ = await context.Request.Body.ReadAsync(new byte[1], context.RequestAborted);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown seam '{seam}'.");
            }

            await nextMiddleware(context);
        });
        next(app);
    };
}

/// <summary>Counts dispatched commands and queries: validation and the use case are reached only through the dispatcher.</summary>
internal sealed class DispatchCounter
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Increment() => Interlocked.Increment(ref _count);

    /// <summary>Wraps the registered <see cref="IDispatcher"/> (test composition only).</summary>
    public static void Install(IServiceCollection services)
    {
        var original = services.Single(static d => d.ServiceType == typeof(IDispatcher));
        var implementation = original.ImplementationType
                             ?? throw new InvalidOperationException("IDispatcher is expected to be registered by type.");
        services.Remove(original);
        services.AddSingleton<DispatchCounter>();
        services.Add(new ServiceDescriptor(typeof(IDispatcher),
            sp => new CountingDispatcher((IDispatcher)ActivatorUtilities.CreateInstance(sp, implementation), sp.GetRequiredService<DispatchCounter>()),
            original.Lifetime));
    }

    private sealed class CountingDispatcher(IDispatcher inner, DispatchCounter counter) : IDispatcher
    {
        public Task<Result<TResult>> SendAsync<TResult>(ICommand<TResult> command, CancellationToken cancellationToken)
        {
            counter.Increment();
            return inner.SendAsync(command, cancellationToken);
        }

        public Task<Result<TResult>> QueryAsync<TResult>(IQuery<TResult> query, CancellationToken cancellationToken)
        {
            counter.Increment();
            return inner.QueryAsync(query, cancellationToken);
        }
    }
}

/// <summary>Every Identity row a bootstrap request can write, and the permits used per quota operation.</summary>
internal sealed record SideEffects(long Users, long Tokens, long Sessions, long Consents, long Outbox, IReadOnlyDictionary<string, long> Permits)
{
    public static async Task<SideEffects> ReadAsync(IDatabaseEndpoints db)
    {
        var rows = await Admin.ColumnAsync<string>(db,
            "SELECT operation || '=' || SUM(permits_used)::text FROM identity.request_quotas GROUP BY operation");
        return new SideEffects(
            await Admin.CountAsync(db, "identity.users"),
            await Admin.CountAsync(db, "identity.user_tokens"),
            await Admin.CountAsync(db, "identity.sessions"),
            await Admin.CountAsync(db, "identity.consent_records"),
            await Admin.CountAsync(db, "identity.outbound_messages"),
            rows.Select(static r => r.Split('=')).ToDictionary(static p => p[0], static p => long.Parse(p[1], CultureInfo.InvariantCulture), StringComparer.Ordinal));
    }

    public long PermitsOf(string operation) => Permits.GetValueOrDefault(operation);

    public void AssertSameAs(SideEffects before, string because)
    {
        Assert.True(Users == before.Users && Tokens == before.Tokens && Sessions == before.Sessions && Consents == before.Consents
                    && Outbox == before.Outbox && Permits.OrderBy(static p => p.Key).SequenceEqual(before.Permits.OrderBy(static p => p.Key)),
            $"{because}: side effects changed from {before} to {this}");
    }

    public override string ToString() =>
        $"users {Users}, tokens {Tokens}, sessions {Sessions}, consents {Consents}, outbox {Outbox}, permits [{string.Join(", ", Permits.OrderBy(static p => p.Key).Select(static p => $"{p.Key}={p.Value}"))}]";
}

/// <summary>
/// The test-only negative control selected by <c>DOCRELAY_SEC_BOOTSTRAP_01_CONTROL</c> (never read by <c>src</c>). Unset:
/// the shipped behaviour. <c>shim-off</c>: the TestServer feature shim stops enforcing (its self-test must fail).
/// Production controls are temporary source edits (evidence §19).
/// </summary>
internal static class BodyLimitControl
{
    public const string Variable = "DOCRELAY_SEC_BOOTSTRAP_01_CONTROL";

    public static string? Current => Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } value ? value : null;

    public static bool ShimEnforcementOff => Current == "shim-off";
}

/// <summary>Log assertions shared by the SEC-BOOTSTRAP-01 tests.</summary>
internal static class BodyLimitLogs
{
    public static IReadOnlyList<CapturedEvent> WarningsAndErrors(EventCapture logs, int from) =>
        [.. logs.Events.Skip(from).Where(static e => e.Level >= LogLevel.Warning)];

    public static string Describe(IEnumerable<CapturedEvent> events) =>
        string.Join("; ", events.Select(static e => $"{e.Level} {e.Category} {e.EventId}"));
}
