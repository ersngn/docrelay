using System.Text.Json;
using System.Text.Unicode;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.Tests.RequirementConsumer.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DocRelay.Tests.RequirementConsumer.Endpoints;

/// <summary>
/// TEST-ONLY probe route (T01 design §5.3 step 1, §5.4; ADR-020 C-9): <c>POST /probe/workspaces/{workspaceId}/requirement-fields</c>.
/// Mapped only by the integration-test host. It takes a concurrency permit before buffering, reads the body counting bytes up
/// to the 16 MiB budget (413 with or without Content-Length), parses the envelope once, and dispatches a slice of the
/// request's own body buffer. It never inspects field content and references no Templates assembly.
/// </summary>
public sealed class RequirementFieldsProbeEndpoints : IEndpointModule
{
    /// <summary>ADR-020 C-9: exactly 16 777 216 bytes.</summary>
    public const int BodyBudget = 16 * 1024 * 1024;

    /// <summary>ADR-020 C-9: envelope → fields → field → config → options → option.</summary>
    public const int MaxDepth = 6;

    private const int InitialBuffer = 64 * 1024;

    public string Name => "RequirementFieldsProbe";

    public void MapEndpoints(IEndpointRouteBuilder api) => api.MapPost("/probe/workspaces/{workspaceId:guid}/requirement-fields", PostAsync);

    private static async Task<IResult> PostAsync(Guid workspaceId, HttpContext http, IDispatcher dispatcher, ProbeBodyGate gate, CancellationToken ct)
    {
        if (!IsJson(http.Request.ContentType))
        {
            return Unreadable();
        }

        if (http.Request.ContentLength > BodyBudget)
        {
            return ApiProblem.Result(ErrorCodes.PayloadTooLarge);
        }

        using var permit = await gate.AcquireAsync(ct); // before any buffering, independently of authorization
        var body = await ReadBodyAsync(http.Request.Body, http.Request.ContentLength, permit, ct);
        if (body is null)
        {
            return ApiProblem.Result(ErrorCodes.PayloadTooLarge);
        }

        if (!TryFindFields(body, out var start, out var length))
        {
            return Unreadable();
        }

        var result = await dispatcher.SendAsync(new ProbeFieldsCommand(workspaceId, body.AsMemory(start, length)), ct);
        return result.ToHttpResult(static r => Results.Text("{\"fields\":[" + string.Join(',', r.CanonicalFields) + "]}", "application/json"));
    }

    private static IResult Unreadable() => ApiProblem.Result(Error.Validation([new FieldError("body", FieldErrorCodes.InvalidFormat)]));

    private static bool IsJson(string? contentType) =>
        contentType is not null && contentType.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The body as the request's own non-pooled array, or null when more than <see cref="BodyBudget"/> bytes arrive (reading
    /// stops there). A known length is read into one exact array; otherwise the buffer grows (up to 2× transiently).
    /// </summary>
    public static async Task<byte[]?> ReadBodyAsync(Stream body, long? contentLength, ProbeBodyGate.Permit permit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(permit);
        var buffer = new byte[contentLength is { } known ? (int)known : InitialBuffer];
        var total = 0;
        while (true)
        {
            if (total == buffer.Length)
            {
                if (contentLength is not null || buffer.Length > BodyBudget)
                {
                    // Declared length reached: one more byte means the client sent more than it declared; or past the budget.
                    var probe = new byte[1];
                    if (await body.ReadAsync(probe, ct) == 0)
                    {
                        break;
                    }

                    return null;
                }

                Array.Resize(ref buffer, Math.Min(buffer.Length * 2, BodyBudget + 1));
            }

            var read = await body.ReadAsync(buffer.AsMemory(total), ct);
            if (read == 0)
            {
                break;
            }

            total += read;
            permit.Buffered(total);
            if (total > BodyBudget)
            {
                return null;
            }
        }

        return total == buffer.Length ? buffer : buffer[..total];
    }

    /// <summary>The envelope parsed once: exactly one member <c>fields</c> holding an array; depth ≤ 6; nothing after it.</summary>
    public static bool TryFindFields(byte[] body, out int start, out int length)
    {
        ArgumentNullException.ThrowIfNull(body);
        start = length = 0;
        if (body.Length == 0 || !Utf8.IsValid(body))
        {
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(body, new JsonReaderOptions { MaxDepth = MaxDepth });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            var found = false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (found || !reader.ValueTextEquals("fields"u8) || !reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    return false;
                }

                start = (int)reader.TokenStartIndex;
                reader.Skip();
                length = (int)reader.BytesConsumed - start;
                found = true;
            }

            return found && reader.TokenType == JsonTokenType.EndObject && !reader.Read();
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>
/// The C-9 concurrency gate for this route (O-T02-4/O-K01-3 pattern): a permit is taken before the body is buffered and
/// released on every path. Counters are evidence for TM-92 (no content).
/// </summary>
public sealed class ProbeBodyGate(int permits)
{
    private readonly SemaphoreSlim _semaphore = new(permits, permits);
    private int _active;
    private int _waiting;
    private int _maxActive;
    private long _acquired;
    private long _released;
    private long _bufferedInFlight;

    public int Permits { get; } = permits;

    public int Active => Volatile.Read(ref _active);

    public int Waiting => Volatile.Read(ref _waiting);

    public int MaxActive => Volatile.Read(ref _maxActive);

    public long Acquired => Interlocked.Read(ref _acquired);

    public long Released => Interlocked.Read(ref _released);

    /// <summary>Bytes currently buffered by requests that hold a permit.</summary>
    public long BufferedInFlight => Interlocked.Read(ref _bufferedInFlight);

    public async Task<Permit> AcquireAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _waiting);
        try
        {
            await _semaphore.WaitAsync(ct);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }

        Interlocked.Increment(ref _acquired);
        var active = Interlocked.Increment(ref _active);
        int seen;
        while (active > (seen = Volatile.Read(ref _maxActive)) && Interlocked.CompareExchange(ref _maxActive, active, seen) != seen)
        {
        }

        return new Permit(this);
    }

    public sealed class Permit(ProbeBodyGate gate) : IDisposable
    {
        private long _buffered;
        private int _disposed;

        public void Buffered(long total)
        {
            Interlocked.Add(ref gate._bufferedInFlight, total - _buffered);
            _buffered = total;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            Interlocked.Add(ref gate._bufferedInFlight, -_buffered);
            Interlocked.Decrement(ref gate._active);
            Interlocked.Increment(ref gate._released);
            gate._semaphore.Release();
        }
    }
}
