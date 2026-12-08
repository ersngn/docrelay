using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;

namespace DocRelay.BuildingBlocks.Endpoints.Security;

/// <summary>A fixed-window limit per client address (configuration section <c>…:PermitLimit</c>, <c>…:WindowSeconds</c>).</summary>
public sealed record ClientRateLimit(int PermitLimit, TimeSpan Window)
{
    /// <summary>Upper bounds of a configured limit (a shared quota store saturates its count at the limit + 1).</summary>
    public const int MaxPermitLimit = 1_000_000;

    public const int MaxWindowSeconds = 86_400;

    /// <summary>The configured values under <paramref name="section"/>, or the reviewed defaults.</summary>
    public static ClientRateLimit From(IConfiguration configuration, string section, int defaultPermitLimit, TimeSpan defaultWindow)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var permit = configuration.GetValue<int?>($"{section}:PermitLimit") ?? defaultPermitLimit;
        var seconds = configuration.GetValue<int?>($"{section}:WindowSeconds") ?? (int)defaultWindow.TotalSeconds;
        if (permit is < 1 or > MaxPermitLimit || seconds is < 1 or > MaxWindowSeconds)
        {
            throw new InvalidOperationException(
                $"{section}: PermitLimit must be within 1–{MaxPermitLimit} and WindowSeconds within 1–{MaxWindowSeconds}.");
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
/// deployment lists explicitly (<see cref="ApiPipeline"/>), never from arbitrary clients. A request whose address is still
/// a configured proxy afterwards (the proxy sent no usable <c>X-Forwarded-For</c>) cannot be attributed to a client: it
/// falls into the shared partition <see cref="Unattributed"/>, and event 42102 reports it at most once a minute.</item>
/// <item>IPv6 addresses are grouped by their /64 prefix, so one attacker cannot create unbounded partitions by rotating
/// addresses inside a subnet; idle partitions are released by the limiter.</item>
/// <item>Process-local: each replica counts on its own, so this is not a global multi-replica quota. The anonymous Identity
/// mutations add a shared quota in PostgreSQL behind it (ADR-015 Amendment A6); this limiter stays the flood shield.</item>
/// </list>
/// </summary>
public static class ApiRateLimiting
{
    /// <summary>The partition of requests that arrive from a configured proxy without a usable client address.</summary>
    public const string Unattributed = "unattributed";

    public static TBuilder RequireClientRateLimit<TBuilder>(this TBuilder builder, string name, ClientRateLimit limit)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(limit);
        return builder.RequireRateLimiting(new ClientAddressPolicy(name, limit));
    }

    /// <summary>
    /// The client partition of a request after forwarded-header processing: <see cref="Unattributed"/> when the address
    /// is itself a configured proxy (compared after mapping IPv4-mapped IPv6 to IPv4, as the forwarded-headers middleware
    /// does), otherwise <see cref="ClientKey"/>.
    /// </summary>
    public static string ClientPartition(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var address = context.Connection.RemoteIpAddress;
        if (address is not null && IsConfiguredProxy(context, address))
        {
            context.RequestServices.GetService<UnattributedRequestLog>()?.Report();
            return Unattributed;
        }

        return ClientKey(address);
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

    private static bool IsConfiguredProxy(HttpContext context, IPAddress address)
    {
        var proxies = context.RequestServices.GetService<IOptions<ForwardedHeadersOptions>>()?.Value.KnownProxies;
        if (proxies is null || proxies.Count == 0)
        {
            return false;
        }

        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return proxies.Any(p => (p.IsIPv4MappedToIPv6 ? p.MapToIPv4() : p).Equals(normalized));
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
            RateLimitPartition.GetFixedWindowLimiter(name + "|" + ClientPartition(httpContext), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = limit.PermitLimit,
                Window = limit.Window,
                QueueLimit = 0,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                AutoReplenishment = true,
            });
    }
}

/// <summary>
/// Event 42102: requests from a configured proxy that carried no usable client address (a misconfigured edge). Logged at
/// most once a minute per host, so such an edge cannot flood the log; no address or header value is logged.
/// </summary>
internal sealed partial class UnattributedRequestLog(ILogger<UnattributedRequestLog> logger)
{
    private static readonly long Interval = 60_000;
    private long _lastReport = long.MinValue;

    public void Report()
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastReport);
        if (last != long.MinValue && now - last < Interval)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastReport, now, last) == last)
        {
            LogUnattributed(logger);
        }
    }

    [LoggerMessage(EventId = 42102, Level = LogLevel.Warning,
        Message = "A request arrived from a configured proxy without a usable client address; it was rate limited in the shared 'unattributed' partition (check that the edge sets X-Forwarded-For)")]
    private static partial void LogUnattributed(ILogger logger);
}
