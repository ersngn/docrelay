using System.Globalization;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.Identity.Application.Abuse;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Identity.Endpoints;

/// <summary>Endpoint metadata: this endpoint consumes a shared per-client quota (checked by the endpoint-coverage test).</summary>
public sealed record SharedClientQuotaMetadata(RequestQuotaOperation Operation);

/// <summary>
/// The shared per-client quota of an anonymous Identity mutation (ADR-015 Amendment A6). It runs after the CSRF check
/// and model binding, before the use case: <see cref="QuotaOutcome.Allowed"/> continues, <see cref="QuotaOutcome.Limited"/>
/// answers 429 <c>RATE_LIMITED</c> with <c>Retry-After</c>, <see cref="QuotaOutcome.Unavailable"/> answers 503. A store
/// fault is not caught: the pipeline answers 500 and the use case never runs. Nothing here depends on an account.
/// </summary>
public static class SharedClientQuota
{
    public static RouteHandlerBuilder RequireSharedClientQuota(this RouteHandlerBuilder builder, RequestQuotaOperation operation, ClientRateLimit limit)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(limit);
        return builder
            .WithMetadata(new SharedClientQuotaMetadata(operation))
            .AddEndpointFilter(async (context, next) =>
            {
                var http = context.HttpContext;
                var decision = await http.RequestServices.GetRequiredService<RequestQuota>()
                    .ConsumeAsync(operation, ApiRateLimiting.ClientPartition(http), limit.PermitLimit, limit.Window, http.RequestAborted)
                    .ConfigureAwait(false);
                switch (decision.Outcome)
                {
                    case QuotaOutcome.Allowed:
                        return await next(context).ConfigureAwait(false);
                    case QuotaOutcome.Limited:
                        http.Response.Headers.RetryAfter = ((long)decision.RetryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                        return ApiProblem.Result(ErrorCodes.RateLimited);
                    default:
                        return ApiProblem.Result(ErrorCodes.ServiceUnavailable);
                }
            });
    }
}
