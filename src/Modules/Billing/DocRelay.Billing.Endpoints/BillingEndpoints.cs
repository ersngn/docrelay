using System.Globalization;
using DocRelay.Billing.Application.Subscriptions;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Billing.Endpoints;

/// <summary><c>SubscriptionView</c> (openapi.yaml): <c>version</c> is a decimal string.</summary>
public sealed record SubscriptionView(
    Guid Id, string Status, Guid? PriceId, DateTimeOffset? PeriodEnd, bool CancelAtPeriodEnd, DateTimeOffset? GraceUntil, string Version);

/// <summary><c>PriceView</c> (openapi.yaml).</summary>
public sealed record PriceView(
    Guid Id, Guid PlanVersionId, string PlanName, string Region, string Currency, string Interval, long AmountMinor,
    int ActiveCollections, int Seats, long StorageBytes);

/// <summary><c>UsageItem</c> (openapi.yaml).</summary>
public sealed record UsageItem(string Dimension, long Limit, long Committed, long Reserved);

/// <summary><c>UsageView</c> (openapi.yaml).</summary>
public sealed record UsageView(IReadOnlyList<UsageItem> Items, DateTimeOffset AsOf);

/// <summary><c>PriceViewPage</c> (openapi.yaml).</summary>
public sealed record PriceViewPage(IReadOnlyList<PriceView> Items, string? NextCursor);

/// <summary>
/// The Billing routes under /api/v1 (design §5.8): getSubscription and listEligiblePrices (B01-T01), getUsage (B01-T02). Both need the business
/// session; the authorizer answers 404 (non-member, inactive member, suspended or foreign workspace) or 403 (Member, Viewer).
/// Workspace authority comes from the current membership, never from the route id. Every response is <c>no-store</c> (API
/// pipeline). No checkout, provider or webhook route exists (B03).
/// </summary>
public sealed class BillingEndpoints : IEndpointModule
{
    public const string RateLimitSection = "Billing:RateLimits";

    public string Name => "Billing";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var configuration = api.ServiceProvider.GetRequiredService<IConfiguration>();
        ClientRateLimit Limit(string operation, int permits) =>
            ClientRateLimit.From(configuration, $"{RateLimitSection}:{operation}", permits, TimeSpan.FromMinutes(1));

        var billing = api.MapGroup("/workspaces/{workspaceId:guid}/billing");
        billing.MapGet("/subscription", GetSubscriptionAsync).RequireClientRateLimit("GetSubscription", Limit("GetSubscription", 240));
        billing.MapGet("/prices", ListEligiblePricesAsync).RequireClientRateLimit("ListEligiblePrices", Limit("ListEligiblePrices", 120));
        billing.MapGet("/usage", GetUsageAsync).RequireClientRateLimit("GetUsage", Limit("GetUsage", 240));
    }

    public static SubscriptionView View(SubscriptionDetails subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        return new SubscriptionView(subscription.Id, subscription.Status, subscription.PriceId, subscription.PeriodEnd,
            subscription.CancelAtPeriodEnd, subscription.GraceUntil, subscription.Version.ToString(CultureInfo.InvariantCulture));
    }

    public static PriceView View(PriceDetails price)
    {
        ArgumentNullException.ThrowIfNull(price);
        return new PriceView(price.Id, price.PlanVersionId, price.PlanName, price.Region, price.Currency, price.Interval, price.AmountMinor,
            price.ActiveCollections, price.Seats, price.StorageBytes);
    }

    private static async Task<IResult> GetSubscriptionAsync(Guid workspaceId, HttpContext http, IDispatcher dispatcher, CancellationToken ct)
    {
        var result = await dispatcher.QueryAsync(new GetSubscriptionQuery(workspaceId), ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return ApiProblem.Result(result.Error);
        }

        Preconditions.SetEntityTag(http.Response, result.Value.EntityTag);
        return TypedResults.Ok(View(result.Value));
    }

    private static async Task<IResult> GetUsageAsync(Guid workspaceId, IDispatcher dispatcher, CancellationToken ct)
    {
        var result = await dispatcher.QueryAsync(new GetUsageQuery(workspaceId), ct).ConfigureAwait(false);
        return result.ToHttpResult(static u => TypedResults.Ok(new UsageView(
            u.Items.Select(static i => new UsageItem(i.Dimension, i.Limit, i.Committed, i.Reserved)).ToList(), u.AsOf)));
    }

    private static async Task<IResult> ListEligiblePricesAsync(Guid workspaceId, string? limit, string? cursor, IDispatcher dispatcher, CancellationToken ct)
    {
        var page = PageQuery.Parse(limit, cursor);
        if (!page.IsSuccess)
        {
            return ApiProblem.Result(page.Error);
        }

        var result = await dispatcher.QueryAsync(new ListEligiblePricesQuery(workspaceId, page.Value), ct).ConfigureAwait(false);
        return result.ToHttpResult(static p => TypedResults.Ok(new PriceViewPage(p.Items.Select(View).ToList(), p.NextCursor)));
    }
}
