using System.Text.Json;
using System.Text.Unicode;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.Templates.Application.Templates;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using KestrelMinDataRate = Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate;

namespace DocRelay.Templates.Endpoints;

/// <summary>How a body read ended: the bytes, a problem to write, or an aborted connection (no response).</summary>
internal sealed record BodyRead(byte[] Buffer, int Length, Error? Problem, bool Aborted)
{
    public ReadOnlyMemory<byte> Bytes => Buffer.AsMemory(0, Length);

    public static BodyRead Fail(Error problem) => new([], 0, problem, false);

    public static BodyRead Abort() => new([], 0, null, true);

    public override string ToString() => $"{nameof(BodyRead)} {{ {Length} bytes }}";
}

/// <summary>
/// T02 request bodies (design §10.1, §20.5, §20.6, §20.9; T01 §5.3 step 1). Nothing here reads a byte before the media type
/// and the declared length are accepted; transport exceptions and the reader's own deadline are handled here (a 408 from the
/// minimum data rate is written as 400, a host-limit 413 as 413, an own deadline aborts), logged at Debug without content,
/// so nothing reaches the exception handler (no Error event per request).
/// </summary>
internal static partial class TemplateBodies
{
    private const int MaxDepth = 6;
    private static readonly Error MediaType = Error.Validation([new FieldError("body", FieldErrorCodes.InvalidFormat)]);
    private static readonly Error Malformed = Error.Validation([new FieldError("body", FieldErrorCodes.InvalidFormat)]);
    private static readonly Error Shape = Error.Validation([new FieldError("body", FieldErrorCodes.Invalid)]);
    private static readonly Error MetadataTooLong = Error.Validation([new FieldError("body", FieldErrorCodes.TooLong)]);
    private static readonly Error TooLarge = new(ErrorCodes.PayloadTooLarge);
    private static readonly Error FieldsRequired = Error.Validation([new FieldError("fields", FieldErrorCodes.Required)]);

    /// <summary>
    /// The media-type rule (§20.5): <c>application/json</c>, type and subtype case-insensitive, parameters ignored; anything
    /// else (missing, <c>text/plain</c>, form, multipart, <c>+json</c> suffixes) is 400 <c>body</c> <c>INVALID_FORMAT</c>.
    /// </summary>
    public static Error? CheckMediaType(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return MediaTypeHeaderValue.TryParse(request.ContentType, out var parsed)
            && parsed.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            ? null
            : MediaType;
    }

    /// <summary>C-9 (§10.1): a declared length over 16 777 216 bytes is 413 before reading.</summary>
    public static Error? CheckDeclaredLength(HttpRequest request) =>
        request?.ContentLength > TemplateAdmissionOptions.C9Bytes ? TooLarge : null;

    /// <summary>
    /// Reads a field-carrying body counting bytes up to C-9 into one non-pooled buffer (with <c>Content-Length</c> exactly
    /// its size; without, a growing buffer, transiently up to twice the bytes). 16 777 217 bytes read → 413. An absolute
    /// deadline (30 s + bytes ÷ 64 KiB/s) and, on HTTP/1.1, a minimum rate (64 KiB/s after a 10 s grace) bound slow bodies.
    /// </summary>
    public static async Task<BodyRead> ReadFieldBodyAsync(HttpContext http, TemplateAdmissionOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        var declared = http.Request.ContentLength;
        // A per-request minimum rate exists on HTTP/1.1 only (Kestrel throws NotSupportedException when it is set on an
        // HTTP/2 or HTTP/3 stream); there the absolute deadline below is the bound (§10.7 "HTTP/2 deadline only").
        if (HttpProtocol.IsHttp11(http.Request.Protocol) && http.Features.Get<IHttpMinRequestBodyDataRateFeature>() is { } rate)
        {
            rate.MinDataRate = new KestrelMinDataRate(options.MinimumBytesPerSecond, TimeSpan.FromSeconds(10));
        }

        using var deadline = new CancellationTokenSource(options.BodyDeadline(declared ?? TemplateAdmissionOptions.C9Bytes));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, deadline.Token);
        var buffer = new byte[declared is { } d ? (int)d : 64 * 1024];
        var length = 0;
        try
        {
            while (true)
            {
                if (length == buffer.Length)
                {
                    if (declared is not null || length > TemplateAdmissionOptions.C9Bytes)
                    {
                        // A declared body is complete at its length (Kestrel enforces it); without one, one byte past C-9 is 413.
                        if (declared is null)
                        {
                            return BodyRead.Fail(TooLarge);
                        }

                        break;
                    }

                    Array.Resize(ref buffer, (int)Math.Min((long)buffer.Length * 2, TemplateAdmissionOptions.C9Bytes + 1));
                }

                var read = await http.Request.Body.ReadAsync(buffer.AsMemory(length), linked.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                length += read;
                if (length > TemplateAdmissionOptions.C9Bytes)
                {
                    return BodyRead.Fail(TooLarge);
                }
            }
        }
        catch (Exception error) when (Transport(error, http, logger, deadline.Token) is { } outcome)
        {
            return outcome;
        }

        return new BodyRead(buffer, length, null, false);
    }

    /// <summary>
    /// The <c>updateTemplateMetadata</c> body (OD-T02-19 (a), accepted): at most 32 768 bytes, 400 <c>body</c> <c>TOO_LONG</c>
    /// on a declared length above it or one byte past it while reading. An absolute deadline for 32 768 bytes (as the field
    /// reader's) bounds a slow body on every protocol (security review MN-2); on HTTP/1.1 Kestrel's default minimum rate
    /// also applies and its 408 is caught here (§20.6).
    /// </summary>
    public static async Task<BodyRead> ReadMetadataBodyAsync(HttpContext http, TemplateAdmissionOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        if (http.Request.ContentLength > TemplateAdmissionOptions.MetadataBodyBytes)
        {
            return BodyRead.Fail(MetadataTooLong);
        }

        using var deadline = new CancellationTokenSource(options.BodyDeadline(TemplateAdmissionOptions.MetadataBodyBytes));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, deadline.Token);
        var buffer = new byte[TemplateAdmissionOptions.MetadataBodyBytes + 1];
        var length = 0;
        try
        {
            int read;
            while ((read = await http.Request.Body.ReadAsync(buffer.AsMemory(length), linked.Token).ConfigureAwait(false)) > 0)
            {
                length += read;
                if (length > TemplateAdmissionOptions.MetadataBodyBytes)
                {
                    return BodyRead.Fail(MetadataTooLong);
                }
            }
        }
        catch (Exception error) when (Transport(error, http, logger, deadline.Token) is { } outcome)
        {
            return outcome;
        }

        return new BodyRead(buffer, length, null, false);
    }

    /// <summary>The envelope of <c>createTemplate</c> (§20.5; T01 §5.3 step 1): one pass, depth ≤ 6, known members once each.</summary>
    public static Result<(TemplateEnvelope Envelope, ReadOnlyMemory<byte> Fields)> ParseCreate(ReadOnlyMemory<byte> body) =>
        ParseEnvelope(body, allowMetadata: true);

    /// <summary>The envelope of <c>replaceTemplateFields</c>: <c>fields</c> only.</summary>
    public static Result<ReadOnlyMemory<byte>> ParseReplace(ReadOnlyMemory<byte> body)
    {
        var parsed = ParseEnvelope(body, allowMetadata: false);
        return parsed.IsSuccess ? parsed.Value.Fields : parsed.Error;
    }

    /// <summary>
    /// The metadata body (§20.9 (a)): shape and JSON types only, presence-aware. A JSON object with only <c>name</c> and
    /// <c>description</c>, each a string at most once; <c>null</c>, another type, a duplicate or unknown member, or <c>{}</c>
    /// is 400 <c>body</c>. Member rules run in the validator after authorization.
    /// </summary>
    public static Result<TemplateEnvelope> ParseMetadata(ReadOnlyMemory<byte> body)
    {
        if (!Utf8.IsValid(body.Span))
        {
            return Malformed;
        }

        var parsed = ParseEnvelope(body, allowMetadata: true, allowFields: false);
        if (!parsed.IsSuccess)
        {
            return parsed.Error;
        }

        var envelope = parsed.Value.Envelope;
        return envelope.Name is null && !envelope.DescriptionPresent ? Shape : envelope; // minProperties: 1
    }

    private static Result<(TemplateEnvelope Envelope, ReadOnlyMemory<byte> Fields)> ParseEnvelope(ReadOnlyMemory<byte> body, bool allowMetadata, bool allowFields = true)
    {
        var reader = new Utf8JsonReader(body.Span, new JsonReaderOptions { MaxDepth = MaxDepth });
        string? name = null;
        string? description = null;
        var descriptionPresent = false;
        ReadOnlyMemory<byte>? fields = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return Malformed;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var member = reader.GetString()!;
                if (!seen.Add(member))
                {
                    return Shape; // duplicate envelope member (T01 §5.3 step 1)
                }

                reader.Read();
                switch (member)
                {
                    case "name" when allowMetadata:
                    case "description" when allowMetadata:
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            return Malformed; // not nullable; strings only
                        }

                        if (member == "name")
                        {
                            name = reader.GetString();
                        }
                        else
                        {
                            description = reader.GetString();
                            descriptionPresent = true;
                        }

                        break;
                    case "fields" when allowFields:
                        if (reader.TokenType != JsonTokenType.StartArray)
                        {
                            return Malformed;
                        }

                        var start = (int)reader.TokenStartIndex;
                        reader.Skip();
                        fields = body[start..(int)reader.BytesConsumed]; // the exact bytes, over the request's own buffer
                        break;
                    default:
                        return Shape; // unknown member (additionalProperties: false); never echoed
                }
            }

            if (reader.Read())
            {
                return Malformed; // trailing content
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return Malformed; // malformed JSON, depth over 6, or an escape that is not valid UTF-16
        }

        if (allowFields && fields is null)
        {
            return FieldsRequired;
        }

        return (new TemplateEnvelope(name, descriptionPresent, description), fields ?? ReadOnlyMemory<byte>.Empty);
    }

    /// <summary>§20.6: transport failures and own deadlines end here; nothing reaches the exception handler.</summary>
    private static BodyRead? Transport(Exception error, HttpContext http, ILogger logger, CancellationToken ownDeadline)
    {
        switch (error)
        {
            case BadHttpRequestException bad:
                LogTransport(logger, bad.StatusCode);
                var (_, code) = ProblemCatalog.ForFrameworkStatus(bad.StatusCode);
                return BodyRead.Fail(new Error(code));
            case OperationCanceledException when ownDeadline.IsCancellationRequested && !http.RequestAborted.IsCancellationRequested:
                LogDeadline(logger);
                http.Abort();
                return BodyRead.Abort();
            case OperationCanceledException or IOException or ConnectionResetException:
                return BodyRead.Abort(); // the client is gone: no response
            default:
                return null;
        }
    }

    [LoggerMessage(EventId = 7201, Level = LogLevel.Debug, Message = "Template request body ended by the transport with status {Status}.")]
    private static partial void LogTransport(ILogger logger, int status);

    [LoggerMessage(EventId = 7202, Level = LogLevel.Debug, Message = "Template request body exceeded its absolute deadline; connection aborted.")]
    private static partial void LogDeadline(ILogger logger);
}
