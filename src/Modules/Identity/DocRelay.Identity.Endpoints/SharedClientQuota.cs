using System.Globalization;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.Identity.Application.Abuse;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DocRelay.Identity.Endpoints;

/// <summary>Endpoint metadata: this endpoint consumes a shared per-client quota (checked by the endpoint-coverage test).</summary>
public sealed record SharedClientQuotaMetadata(RequestQuotaOperation Operation);

/// <summary>
/// The shared per-client quota of an anonymous Identity mutation (ADR-015 Amendment A6). It runs after the CSRF check
/// and model binding, before the use case: <see cref="QuotaOutcome.Allowed"/> continues, <see cref="QuotaOutcome.Limited"/>
/// answers 429 <c>RATE_LIMITED</c> with <c>Retry-After</c> (event 42101 at Debug, the operation only),
/// <see cref="QuotaOutcome.Unavailable"/> answers 503. A store fault is not caught: the pipeline answers 500 and the use
/// case never runs. A body that did not bind (the framework has already set 400 when it runs the filters) passes through
/// without consuming a permit. Nothing here depends on an account.
/// </summary>
public static partial class SharedClientQuota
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
                if (http.Response.StatusCode == StatusCodes.Status400BadRequest)
                {
                    return await next(context).ConfigureAwait(false); // binding failed: the framework answers 400
                }

                var decision = await http.RequestServices.GetRequiredService<RequestQuota>()
                    .ConsumeAsync(operation, ApiRateLimiting.ClientPartition(http), limit.PermitLimit, limit.Window, http.RequestAborted)
                    .ConfigureAwait(false);
                switch (decision.Outcome)
                {
                    case QuotaOutcome.Allowed:
                        return await next(context).ConfigureAwait(false);
                    case QuotaOutcome.Limited:
                        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SharedClientQuota).FullName!);
                        if (logger.IsEnabled(LogLevel.Debug))
                        {
                            LogLimited(logger, operation);
                        }

                        http.Response.Headers.RetryAfter = ((long)decision.RetryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                        return ApiProblem.Result(ErrorCodes.RateLimited);
                    default:
                        return ApiProblem.Result(ErrorCodes.ServiceUnavailable);
                }
            });
    }

    [LoggerMessage(EventId = 42101, Level = LogLevel.Debug, Message = "A request exceeded the shared quota of {Operation}")]
    private static partial void LogLimited(ILogger logger, RequestQuotaOperation operation);
}
