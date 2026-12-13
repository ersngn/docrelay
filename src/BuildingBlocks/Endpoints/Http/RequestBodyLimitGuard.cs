using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace DocRelay.BuildingBlocks.Endpoints.Http;

/// <summary>
/// G1, the effective request-body limit guard (SEC-BOOTSTRAP-01 §17.6, OD-B-10; ADR-014 §3). It runs after authorization
/// and before the endpoint (so before binding, the shared quota, validation and the handler), only for endpoints that carry
/// <see cref="RequestBodyLimit"/>. Routing applies a size limit only when the server offers a writable
/// <see cref="IHttpMaxRequestBodySizeFeature"/> and otherwise lets the request continue (it fails open); this guard fails
/// closed instead. The request passes when the server's effective limit is finite, valid and at most the endpoint's bound
/// (the smallest of its markers), which includes a read-only feature that is already that strict. Otherwise the server
/// cannot enforce the contract: 500 <c>INTERNAL_ERROR</c> and one Error event naming only the route pattern. It never reads
/// the body. It checks enforcement at its own position only: it cannot undo a body read that happened before it ran.
/// </summary>
internal sealed partial class RequestBodyLimitGuard(RequestDelegate next, ILogger<RequestBodyLimitGuard> logger)
{
    public const int UnenforceableEventId = 42103;

    public Task InvokeAsync(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        if (endpoint is null || Bound(endpoint.Metadata) is not { } bound)
        {
            return next(context);
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize is { } effective && effective >= 0 && effective <= bound)
        {
            return next(context);
        }

        LogUnenforceable(logger, (endpoint as RouteEndpoint)?.RoutePattern.RawText ?? "(no route pattern)");
        return ApiProblem.WriteAsync(context, new Error(ErrorCodes.InternalError));
    }

    /// <summary>The smallest <see cref="RequestBodyLimit"/> of the endpoint; null when it carries none (the guard is inactive).</summary>
    private static long? Bound(EndpointMetadataCollection metadata)
    {
        long? bound = null;
        foreach (var limit in metadata.GetOrderedMetadata<RequestBodyLimit>())
        {
            bound = bound is { } current ? Math.Min(current, limit.Bytes) : limit.Bytes;
        }

        return bound;
    }

    [LoggerMessage(EventId = UnenforceableEventId, Level = LogLevel.Error,
        Message = "The request-body limit of {RoutePattern} is not enforced by the server; the request was refused (check the hosting server and any middleware that reads the body before routing)")]
    private static partial void LogUnenforceable(ILogger logger, string routePattern);
}
