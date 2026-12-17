using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.Templates.Application.Templates;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.Logging;
using KestrelMinDataRate = Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate;

namespace DocRelay.Templates.Endpoints;

/// <summary>
/// Streams <c>TemplateVersionView</c> data (design §10.4, §21.5 D; O-T02-9): canonical field strings written as raw JSON
/// values, in bounded chunks flushed with back-pressure, under an absolute response deadline min(30 s + bytes ÷ 64 KiB/s,
/// T_resp_max) and, on HTTP/1.1, a minimum response rate. An own deadline or a write failure aborts the connection and is
/// logged at Debug without content (§20.6); after the first byte, an abort never leaves a well-formed JSON end.
/// </summary>
internal static partial class TemplateEmission
{
    private const int FlushThreshold = 64 * 1024;

    public static IResult Version(TemplateVersionDetails details, int status, string? location, TemplateAdmissionOptions options, ILogger logger) =>
        new VersionResult(details, status, location, options, logger);

    public static IResult Page(
        IReadOnlyList<VersionMeasure> items, string? nextCursor, Func<VersionMeasure, CancellationToken, Task<Result<TemplateVersionDetails>>> load,
        TemplateAdmissionOptions options, ILogger logger) =>
        new PageResult(items, nextCursor, load, options, logger);

    /// <summary>
    /// The exact UTF-8 bytes a version emits: its canonical field strings (written verbatim), their separators and the fixed
    /// envelope (ids, revision, flags; at most 256 bytes). The deadline formula (§10.4, §21.5 D) is on these bytes (code review
    /// Minor 3: an upper bound of three bytes per character tripled the deadline).
    /// </summary>
    private static long SizeOf(TemplateVersionDetails details) =>
        details.CanonicalFields.Sum(static f => (long)Encoding.UTF8.GetByteCount(f) + 1) + 256;

    private static void Prepare(HttpContext http, TemplateAdmissionOptions options)
    {
        // HTTP/1.1 only (not supported on HTTP/2 and HTTP/3 streams; the response deadline is the bound there).
        if (HttpProtocol.IsHttp11(http.Request.Protocol) && http.Features.Get<IHttpMinResponseDataRateFeature>() is { } rate)
        {
            rate.MinDataRate = new KestrelMinDataRate(options.MinimumBytesPerSecond, TimeSpan.FromSeconds(10));
        }

        http.Response.ContentType = "application/json; charset=utf-8";
    }

    private static async Task WriteVersionAsync(PipeWriter writer, TemplateVersionDetails d, CancellationToken ct)
    {
        Write(writer, string.Create(CultureInfo.InvariantCulture,
            $"{{\"id\":\"{d.Id:D}\",\"templateId\":\"{d.TemplateId:D}\",\"revision\":{d.Revision},\"published\":{(d.Published ? "true" : "false")},\"fields\":["));
        for (var i = 0; i < d.CanonicalFields.Count; i++)
        {
            if (i > 0)
            {
                Write(writer, ",");
            }

            Write(writer, d.CanonicalFields[i]);
            if (writer.UnflushedBytes >= FlushThreshold)
            {
                await FlushAsync(writer, ct).ConfigureAwait(false);
            }
        }

        Write(writer, string.Create(CultureInfo.InvariantCulture, $"],\"version\":\"{d.Version}\"}}"));
    }

    private static void Write(PipeWriter writer, string text)
    {
        var span = writer.GetSpan(Encoding.UTF8.GetMaxByteCount(text.Length));
        writer.Advance(Encoding.UTF8.GetBytes(text, span));
    }

    private static async Task FlushAsync(PipeWriter writer, CancellationToken ct)
    {
        var result = await writer.FlushAsync(ct).ConfigureAwait(false);
        if (result.IsCanceled || result.IsCompleted)
        {
            throw new OperationCanceledException(ct);
        }
    }

    /// <summary>§20.6: an own deadline or a write failure aborts; a client abort ends without a response; never an Error event.</summary>
    private static bool Ended(Exception error, HttpContext http, ILogger logger, CancellationToken ownDeadline)
    {
        switch (error)
        {
            case OperationCanceledException when ownDeadline.IsCancellationRequested && !http.RequestAborted.IsCancellationRequested:
                LogDeadline(logger);
                http.Abort();
                return true;
            case OperationCanceledException or IOException or ConnectionResetException or InvalidOperationException { InnerException: IOException }:
                LogWriteFailure(logger);
                http.Abort();
                return true;
            default:
                return false;
        }
    }

    [LoggerMessage(EventId = 7203, Level = LogLevel.Debug, Message = "Template response exceeded its absolute deadline; connection aborted.")]
    private static partial void LogDeadline(ILogger logger);

    [LoggerMessage(EventId = 7204, Level = LogLevel.Debug, Message = "Template response write ended by the client or the transport; connection aborted.")]
    private static partial void LogWriteFailure(ILogger logger);

    [LoggerMessage(EventId = 7205, Level = LogLevel.Debug, Message = "A version page item could not be emitted ({Code}: changed between the passes, slot refused or stored fault); connection aborted.")]
    private static partial void LogBetweenPasses(ILogger logger, string code);

    private sealed class VersionResult(TemplateVersionDetails details, int status, string? location, TemplateAdmissionOptions options, ILogger logger)
        : IResult, IStatusCodeHttpResult
    {
        public int? StatusCode => status;

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            Prepare(httpContext, options);
            httpContext.Response.StatusCode = status;
            Preconditions.SetEntityTag(httpContext.Response, details.EntityTag);
            if (location is not null)
            {
                httpContext.Response.Headers.Location = location;
            }

            using var deadline = new CancellationTokenSource(options.ResponseDeadline(SizeOf(details)));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(httpContext.RequestAborted, deadline.Token);
            try
            {
                await WriteVersionAsync(httpContext.Response.BodyWriter, details, linked.Token).ConfigureAwait(false);
                await FlushAsync(httpContext.Response.BodyWriter, linked.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (Ended(error, httpContext, logger, deadline.Token))
            {
            }
        }
    }

    /// <summary>
    /// The emission pass of <c>listTemplateVersions</c> (design §10.3 step 3): headers already decided by the verification pass;
    /// each version is loaded again (its own slot, VBM), emitted and flushed before the next is loaded. A change between the
    /// passes, a slot timeout or a load error aborts the connection (no well-formed 200).
    /// </summary>
    private sealed class PageResult(
        IReadOnlyList<VersionMeasure> items, string? nextCursor, Func<VersionMeasure, CancellationToken, Task<Result<TemplateVersionDetails>>> load,
        TemplateAdmissionOptions options, ILogger logger) : IResult, IStatusCodeHttpResult
    {
        public int? StatusCode => StatusCodes.Status200OK;

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            Prepare(httpContext, options);
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            // min(30 s + summed page bytes ÷ 64 KiB/s, T_resp_max) on the bytes actually emitted: the deadline starts at the
            // grace and is extended by each version's exact bytes when it is loaded, never past T_resp_max from the start.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long emitted = 256;
            using var deadline = new CancellationTokenSource(options.ResponseDeadline(emitted));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(httpContext.RequestAborted, deadline.Token);
            var writer = httpContext.Response.BodyWriter;
            try
            {
                Write(writer, "{\"items\":[");
                for (var i = 0; i < items.Count; i++)
                {
                    var item = await load(items[i], linked.Token).ConfigureAwait(false);
                    if (!item.IsSuccess)
                    {
                        LogBetweenPasses(logger, item.Error.Code);
                        httpContext.Abort();
                        return;
                    }

                    if (i > 0)
                    {
                        Write(writer, ",");
                    }

                    emitted += SizeOf(item.Value);
                    var remaining = options.ResponseDeadline(emitted) - clock.Elapsed;
                    deadline.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
                    await WriteVersionAsync(writer, item.Value, linked.Token).ConfigureAwait(false);
                    await FlushAsync(writer, linked.Token).ConfigureAwait(false); // back-pressure before the next load
                }

                Write(writer, "],\"nextCursor\":" + (nextCursor is null ? "null" : JsonSerializer.Serialize(nextCursor)) + "}");
                await FlushAsync(writer, linked.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (Ended(error, httpContext, logger, deadline.Token))
            {
            }
        }
    }
}
