using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;

namespace DocRelay.BuildingBlocks.Endpoints.Security;

/// <summary>A fixed-window limit per client address (configuration section <c>…:PermitLimit</c>, <c>…:WindowSeconds</c>).</summary>
public sealed record ClientRateLimit(int PermitLimit, TimeSpan Window)
{
    /// <summary>The configured values under <paramref name="section"/>, or the reviewed defaults.</summary>
    public static ClientRateLimit From(IConfiguration configuration, string section, int defaultPermitLimit, TimeSpan defaultWindow)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var permit = configuration.GetValue<int?>($"{section}:PermitLimit") ?? defaultPermitLimit;
        var seconds = configuration.GetValue<int?>($"{section}:WindowSeconds") ?? (int)defaultWindow.TotalSeconds;
        if (permit < 1 || seconds < 1)
        {
            throw new InvalidOperationException($"{section}: PermitLimit and WindowSeconds must be positive.");
        }

        return new ClientRateLimit(permit, TimeSpan.FromSeconds(seconds));
    }
}

/// <summary>
/// The built-in ASP.NET Core rate limiter for public endpoints (I01-T01 owner decision D7), with no new dependency.
/// <list type="bullet">
/// <item>Fixed window per client address, zero queueing: excess requests are rejected at once with 429
/// <c>RATE_LIMITED</c> (localized Problem Details) and <c>Retry-After</c>.</item>
/// <item>The client address is the connection's remote address. Forwarded headers are honoured only from proxies the
/// deployment lists explicitly (<see cref="ApiPipeline"/>), never from arbitrary clients.</item>
/// <item>IPv6 addresses are grouped by their /64 prefix, so one attacker cannot create unbounded partitions by rotating
/// addresses inside a subnet; idle partitions are released by the limiter.</item>
/// <item>Process-local: each replica counts on its own, so this is not a global multi-replica quota (T03 revisits
/// distributed abuse resistance).</item>
/// </list>
/// </summary>
public static class ApiRateLimiting
{
    public static TBuilder RequireClientRateLimit<TBuilder>(this TBuilder builder, string name, ClientRateLimit limit)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(limit);
        return builder.RequireRateLimiting(new ClientAddressPolicy(name, limit));
    }

    /// <summary>The partition key of a remote address (IPv6: its /64 prefix).</summary>
    public static string ClientKey(IPAddress? address)
    {
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    internal static async ValueTask RejectAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        await ApiProblem.WriteAsync(context.HttpContext, new Error(ErrorCodes.RateLimited)).ConfigureAwait(false);
    }

    private sealed class ClientAddressPolicy(string name, ClientRateLimit limit) : IRateLimiterPolicy<string>
    {
        public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected => RejectAsync;

        public RateLimitPartition<string> GetPartition(HttpContext httpContext) =>
            RateLimitPartition.GetFixedWindowLimiter(name + "|" + ClientKey(httpContext.Connection.RemoteIpAddress), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = limit.PermitLimit,
                Window = limit.Window,
                QueueLimit = 0,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                AutoReplenishment = true,
            });
    }
}
