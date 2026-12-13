using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;

namespace DocRelay.BuildingBlocks.Endpoints.Http;

/// <summary>
/// The request-body limit of an endpoint, in bytes as received (for chunked transfer including the chunk framing;
/// SEC-BOOTSTRAP-01, ADR-014 §3). Routing applies it to the server's request-body size feature before the endpoint runs,
/// so the server refuses a larger body with 413 <c>PAYLOAD_TOO_LARGE</c> before it is parsed; the body-limit guard
/// (<see cref="RequestBodyLimitGuard"/>) refuses the request with 500 when the server cannot make the limit effective.
/// </summary>
public sealed class RequestBodyLimit : IRequestSizeLimitMetadata
{
    public RequestBodyLimit(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        Bytes = bytes;
    }

    public long Bytes { get; }

    public long? MaxRequestBodySize => Bytes;
}

public static class RequestBodyLimitExtensions
{
    /// <summary>Limits the request body of the endpoint (see <see cref="RequestBodyLimit"/>).</summary>
    public static TBuilder WithRequestBodyLimit<TBuilder>(this TBuilder builder, long bytes)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(new RequestBodyLimit(bytes));
    }
}
