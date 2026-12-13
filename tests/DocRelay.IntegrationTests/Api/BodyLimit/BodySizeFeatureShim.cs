using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace DocRelay.IntegrationTests.Api.BodyLimit;

/// <summary>
/// TEST-ONLY emulation of Kestrel's <see cref="IHttpMaxRequestBodySizeFeature"/> for TestServer, which has none (design
/// §17.6, approved with OD-B-10). Without it the body-limit guard would refuse every TestServer request to a guarded route.
/// It supplies the feature's semantics so functional tests run the production pipeline; it is <b>not</b> transport
/// evidence (it counts decoded bytes, not chunk framing, and closes no connection). Every enforcement claim rests on the
/// real-Kestrel tests. It lives in the test project only, so no production composition can load it.
/// <list type="bullet">
/// <item>default 30 000 000 bytes (Kestrel's <c>MaxRequestBodySize</c>);</item>
/// <item><c>IsReadOnly</c> becomes true on the first read; setting the value then throws <see cref="InvalidOperationException"/>;</item>
/// <item>a declared <c>Content-Length</c> above the limit fails on the first read; reads past the limit fail; both with
/// <see cref="BadHttpRequestException"/> 413, as Kestrel's do;</item>
/// <item>both read paths are bounded: <c>Request.Body</c> is replaced by the limiting stream, and <c>Request.BodyReader</c>
/// by a pipe over it (TestServer's own pipe feature would bypass the stream).</item>
/// </list>
/// </summary>
internal sealed class BodySizeFeatureShim : IHttpMaxRequestBodySizeFeature
{
    public const long KestrelDefault = 30_000_000;

    private long? _limit = KestrelDefault;

    public bool Started { get; private set; }

    public bool IsReadOnly => Started;

    public long? MaxRequestBodySize
    {
        get => _limit;
        set
        {
            if (IsReadOnly)
            {
                throw new InvalidOperationException("The maximum request body size cannot be modified after the app has already started reading the request body.");
            }

            ArgumentOutOfRangeException.ThrowIfNegative(value ?? 0, nameof(value));
            _limit = value;
        }
    }

    /// <summary>Installs the shim on a request that has no size feature (TestServer); a real server's feature is left alone.</summary>
    public static void Install(HttpContext context)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is not null)
        {
            return;
        }

        var shim = new BodySizeFeatureShim();
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(shim);
        context.Request.Body = new LimitedBody(context.Request.Body, shim, context.Request.ContentLength);
        // A pipe over the limiting stream (re-created by the feature if the body stream is replaced later).
        context.Features.Set<IRequestBodyPipeFeature>(new RequestBodyPipeFeature(context));
    }

    private sealed class LimitedBody(Stream inner, BodySizeFeatureShim shim, long? declared) : Stream
    {
        private long _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Start();
            return Counted(inner.Read(buffer, offset, count));
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Start();
            return Counted(await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken));
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Start();
            return Counted(await inner.ReadAsync(buffer, cancellationToken));
        }

        private void Start()
        {
            var first = !shim.Started;
            shim.Started = true;
            if (first && !BodyLimitControl.ShimEnforcementOff && shim.MaxRequestBodySize is { } limit && declared > limit)
            {
                throw TooLarge();
            }
        }

        private int Counted(int n)
        {
            _read += n;
            if (!BodyLimitControl.ShimEnforcementOff && shim.MaxRequestBodySize is { } limit && _read > limit)
            {
                throw TooLarge();
            }

            return n;
        }

        private static BadHttpRequestException TooLarge() => new("Request body too large.", StatusCodes.Status413PayloadTooLarge);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>Installs <see cref="BodySizeFeatureShim"/> on every request of a TestServer host (registered by <see cref="TestApiHost"/>).</summary>
internal sealed class BodySizeFeatureShimStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(static (context, nextMiddleware) =>
        {
            BodySizeFeatureShim.Install(context);
            return nextMiddleware(context);
        });
        next(app);
    };
}
