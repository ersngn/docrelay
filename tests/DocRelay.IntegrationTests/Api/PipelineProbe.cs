using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Encodings.Web;
using DocRelay.BuildingBlocks.Application.Concurrency;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Validation;
using FluentValidation;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocRelay.IntegrationTests.Api;

/// <summary>
/// TEST-ONLY endpoint module that exercises the F03 pipeline end to end. It is mapped only by
/// <see cref="TestApiHost"/>, never by the production <c>ApiModuleCatalog</c>, and its routes are not part
/// of the OpenAPI contract. All data is synthetic and in memory.
/// </summary>
internal sealed class PipelineProbeEndpoints : IEndpointModule
{
    public const string ItemResource = "probe-item";

    public string Name => "Probe";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var probe = api.MapGroup("/probe");

        probe.MapGet("/csrf", static (HttpContext context, IAntiforgery antiforgery) =>
            TypedResults.Ok(new { token = antiforgery.GetAndStoreTokens(context).RequestToken })).AllowAnonymous();

        probe.MapGet("/me", static (ICurrentActor actor) => TypedResults.Ok(new { subject = actor.SubjectId }));
        // Audience-bound probes (I02, API-01 business half): stand-ins for recipient (A02) and platform (H03) endpoints.
        probe.MapGet("/recipient-only", static (ICurrentActor actor) => actor.Audience == ActorAudience.Recipient
            ? Results.Ok() : ApiProblem.Result(Error.Forbidden));
        probe.MapGet("/platform-only", static (ICurrentActor actor) => actor.Audience == ActorAudience.Platform
            ? Results.Ok() : ApiProblem.Result(Error.Forbidden));
        probe.MapGet("/admin", static () => TypedResults.Ok()).RequireAuthorization(static p => p.RequireClaim("role", "admin"));
        probe.MapPost("/anonymous-mutation", static () => TypedResults.NoContent()).AllowAnonymous();
        probe.MapPost("/webhook", static () => TypedResults.NoContent()).AllowAnonymous().DisableCsrf();
        probe.MapGet("/boom", static IResult () => throw new InvalidOperationException("secret internal detail")).AllowAnonymous();

        var items = probe.MapGroup("/workspaces/{workspaceId:guid}/items");

        items.MapGet("", static async (Guid workspaceId, string? status, string? limit, string? cursor, IDispatcher dispatcher, CancellationToken ct) =>
        {
            var page = PageQuery.Parse(limit, cursor);
            if (!page.IsSuccess)
            {
                return BuildingBlocks.Endpoints.Problems.ApiProblem.Result(page.Error);
            }

            return (await dispatcher.QueryAsync(new ListItems(workspaceId, status, page.Value), ct)).ToHttpResult(TypedResults.Ok);
        });

        items.MapPost("", static async (Guid workspaceId, CreateItemBody body, HttpContext http, IDispatcher dispatcher, CancellationToken ct) =>
        {
            var idempotency = IdempotencyKeys.Create(http, "probe.items.create", $"workspaces/{workspaceId}/items", body);
            var result = await dispatcher.SendAsync(new CreateItem(workspaceId, body.Name, body.Status, idempotency), ct);
            return result.ToHttpResult(item =>
            {
                Preconditions.SetEntityTag(http.Response, item.ETag);
                return TypedResults.Created($"/api/v1/probe/workspaces/{workspaceId}/items/{item.Id}", item);
            });
        }).RequireIdempotencyKey();

        items.MapGet("/{itemId:guid}", static async (Guid workspaceId, Guid itemId, HttpContext http, IDispatcher dispatcher, CancellationToken ct) =>
            (await dispatcher.QueryAsync(new GetItem(workspaceId, itemId), ct)).ToHttpResult(item =>
            {
                Preconditions.SetEntityTag(http.Response, item.ETag);
                return TypedResults.Ok(item);
            }));

        items.MapPut("/{itemId:guid}", static async (Guid workspaceId, Guid itemId, RenameItemBody body, HttpContext http, IDispatcher dispatcher, CancellationToken ct) =>
            (await dispatcher.SendAsync(new RenameItem(workspaceId, itemId, body.Name, Preconditions.Get(http)), ct)).ToHttpResult(item =>
            {
                Preconditions.SetEntityTag(http.Response, item.ETag);
                return TypedResults.Ok(item);
            })).RequireIfMatch();
    }
}

internal sealed record CreateItemBody(string Name, ProbeStatus Status);

internal sealed record RenameItemBody(string Name);

internal enum ProbeStatus { Active, ReadyForReview }

internal sealed record ItemView(Guid Id, string Name, ProbeStatus Status, string Version, string ETag);

internal sealed record CreateItem(Guid WorkspaceSelector, string Name, ProbeStatus Status, IdempotencyRequest Idempotency)
    : ICommand<ItemView>, IIdempotentCommand;

internal sealed record RenameItem(Guid WorkspaceSelector, Guid ItemId, string Name, Precondition Precondition) : ICommand<ItemView>;

internal sealed record GetItem(Guid WorkspaceSelector, Guid ItemId) : IQuery<ItemView>;

internal sealed record ListItems(Guid WorkspaceSelector, string? Status, PageRequest Page) : IQuery<Page<ItemView>>;

/// <summary>Synthetic membership and item store shared by one test host.</summary>
internal sealed class ProbeData
{
    public static readonly Guid WorkspaceA = Guid.Parse("0193f000-0000-7000-8000-0000000000a1");
    public static readonly Guid WorkspaceB = Guid.Parse("0193f000-0000-7000-8000-0000000000b1");
    public static readonly Guid WorkspaceC = Guid.Parse("0193f000-0000-7000-8000-0000000000c1");

    /// <summary>member-ab belongs to A and B; member-a to A only; nobody to C.</summary>
    public Dictionary<string, Guid[]> Memberships { get; } = new(StringComparer.Ordinal)
    {
        ["member-ab"] = [WorkspaceA, WorkspaceB],
        ["member-a"] = [WorkspaceA],
    };

    public ConcurrentDictionary<Guid, Item> Items { get; } = new();

    private long _clock;

    public DateTimeOffset NextTimestamp() => DateTimeOffset.UnixEpoch.AddYears(56).AddSeconds(Interlocked.Increment(ref _clock));

    public int CreateCount;

    public sealed record Item(Guid Id, Guid WorkspaceId, string Name, ProbeStatus Status, long Version, DateTimeOffset CreatedAt);

    public static ItemView View(Item item) =>
        new(item.Id, item.Name, item.Status, item.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
            EntityTag.For(PipelineProbeEndpoints.ItemResource, item.Id, ActorAudience.Business, "detail", item.Version));
}

/// <summary>Route ids are selectors: allowed only when the actor's membership covers the workspace (else 404).</summary>
internal sealed class ProbeAuthorizer(ProbeData data)
    : IRequestAuthorizer<CreateItem>, IRequestAuthorizer<RenameItem>, IRequestAuthorizer<GetItem>, IRequestAuthorizer<ListItems>
{
    public Task<AuthorizationDecision> AuthorizeAsync(CreateItem request, ICurrentActor actor, CancellationToken cancellationToken) => Decide(request.WorkspaceSelector, actor);

    public Task<AuthorizationDecision> AuthorizeAsync(RenameItem request, ICurrentActor actor, CancellationToken cancellationToken) => Decide(request.WorkspaceSelector, actor);

    public Task<AuthorizationDecision> AuthorizeAsync(GetItem request, ICurrentActor actor, CancellationToken cancellationToken) => Decide(request.WorkspaceSelector, actor);

    public Task<AuthorizationDecision> AuthorizeAsync(ListItems request, ICurrentActor actor, CancellationToken cancellationToken) => Decide(request.WorkspaceSelector, actor);

    private Task<AuthorizationDecision> Decide(Guid selector, ICurrentActor actor) =>
        Task.FromResult(actor.Audience == ActorAudience.Business
            && data.Memberships.TryGetValue(actor.SubjectId!, out var workspaces) && workspaces.Contains(selector)
                ? AuthorizationDecision.AllowWorkspace(selector)
                : AuthorizationDecision.Deny(Error.NotFound));
}

internal sealed class CreateItemValidator : AbstractValidator<CreateItem>
{
    public CreateItemValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(20);
    }
}

/// <summary>Handlers read the workspace from the authorized scope only, never from the request selector.</summary>
internal sealed class ProbeHandlers(ProbeData data, IWorkspaceScope scope, ICurrentActor actor, ICursorProtector cursors)
    : ICommandHandler<CreateItem, ItemView>, IIdempotentHandler<CreateItem, ItemView>,
      ICommandHandler<RenameItem, ItemView>, IQueryHandler<GetItem, ItemView>, IQueryHandler<ListItems, Page<ItemView>>
{
    private Guid Workspace => scope.WorkspaceId ?? throw new InvalidOperationException("No authorized scope.");

    public async Task<Result<ItemView>> HandleAsync(CreateItem command, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref data.CreateCount);
        await Task.Delay(50, cancellationToken); // widen the race window for the concurrency test
        var item = new ProbeData.Item(Guid.CreateVersion7(), Workspace, command.Name, command.Status, 1, data.NextTimestamp());
        data.Items[item.Id] = item;
        return ProbeData.View(item);
    }

    public IdempotencyReceipt CreateReceipt(ItemView result) => new(result.Id, StatusCodes.Status201Created);

    public Task<Result<ItemView>> ReplayAsync(CreateItem command, IdempotencyReceipt receipt, CancellationToken cancellationToken) =>
        Task.FromResult(Find(receipt.ResourceId!.Value));

    public Task<Result<ItemView>> HandleAsync(RenameItem command, CancellationToken cancellationToken)
    {
        if (!data.Items.TryGetValue(command.ItemId, out var item) || item.WorkspaceId != Workspace)
        {
            return Task.FromResult<Result<ItemView>>(Error.NotFound);
        }

        // Compare against the current version inside the unit of work (412 on a stale tag).
        if (!command.Precondition.Matches(ProbeData.View(item).ETag))
        {
            return Task.FromResult<Result<ItemView>>(Error.VersionMismatch);
        }

        var updated = item with { Name = command.Name, Version = item.Version + 1 };
        return Task.FromResult<Result<ItemView>>(data.Items.TryUpdate(item.Id, updated, item)
            ? ProbeData.View(updated)
            : Error.VersionMismatch);
    }

    public Task<Result<ItemView>> HandleAsync(GetItem query, CancellationToken cancellationToken) => Task.FromResult(Find(query.ItemId));

    public Task<Result<Page<ItemView>>> HandleAsync(ListItems query, CancellationToken cancellationToken)
    {
        var binding = CursorBinding.ForCurrent(scope, actor, "probe.items", FilterDigest.Compute([new("status", query.Status)]), "created_at:asc,id:asc");
        var start = CursorPaging.Start(cursors, query.Page, binding);
        if (!start.IsSuccess)
        {
            return Task.FromResult<Result<Page<ItemView>>>(start.Error);
        }

        var rows = data.Items.Values
            .Where(i => i.WorkspaceId == Workspace && (query.Status is null || Wire(i.Status) == query.Status))
            .OrderBy(i => i.CreatedAt).ThenBy(i => i.Id)
            .Where(i => start.Value is not { } after || i.CreatedAt > after.Timestamp || (i.CreatedAt == after.Timestamp && i.Id.CompareTo(after.Id) > 0))
            .Take(query.Page.Limit + 1)
            .ToList();

        var page = CursorPaging.ToPage(rows, query.Page.Limit, i => new KeysetPosition(i.CreatedAt, i.Id), cursors, binding);
        return Task.FromResult<Result<Page<ItemView>>>(new Page<ItemView>(page.Items.Select(ProbeData.View).ToList(), page.NextCursor));
    }

    private static string Wire(ProbeStatus status) => status == ProbeStatus.Active ? "active" : "ready_for_review";

    private Result<ItemView> Find(Guid id) =>
        data.Items.TryGetValue(id, out var item) && item.WorkspaceId == Workspace ? ProbeData.View(item) : Error.NotFound;
}

/// <summary>
/// TEST-ONLY authentication: reads synthetic subject/audience/role headers. It stands in for the I02/A02
/// schemes and never ships. Its challenge would redirect, proving the API never invokes it.
/// </summary>
internal sealed class TestAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";
    public const string SubjectHeader = "X-Test-Subject";
    public const string AudienceHeader = "X-Test-Audience";
    public const string RoleHeader = "X-Test-Role";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var subject = Request.Headers[SubjectHeader].ToString();
        if (subject.Length == 0)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        List<Claim> claims = [new(ActorClaims.Subject, subject), new(ActorClaims.Audience, Request.Headers[AudienceHeader].ToString() is { Length: > 0 } a ? a : "business")];
        if (Request.Headers[RoleHeader].ToString() is { Length: > 0 } role)
        {
            claims.Add(new Claim("role", role));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName, ActorClaims.Subject, "role"));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Redirect("/login");
        return Task.CompletedTask;
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.Redirect("/denied");
        return Task.CompletedTask;
    }
}

internal static class ProbeRegistration
{
    public static void AddPipelineProbe(this IServiceCollection services)
    {
        services.AddSingleton<ProbeData>();
        services.AddScoped<ProbeHandlers>();
        services.AddCommandHandler<CreateItem, ItemView, ProbeHandlers>();
        services.AddCommandHandler<RenameItem, ItemView, ProbeHandlers>();
        services.AddQueryHandler<GetItem, ItemView, ProbeHandlers>();
        services.AddQueryHandler<ListItems, Page<ItemView>, ProbeHandlers>();
        services.AddRequestAuthorizer<CreateItem, ProbeAuthorizer>();
        services.AddRequestAuthorizer<RenameItem, ProbeAuthorizer>();
        services.AddRequestAuthorizer<GetItem, ProbeAuthorizer>();
        services.AddRequestAuthorizer<ListItems, ProbeAuthorizer>();
        services.AddRequestValidator<CreateItem, CreateItemValidator>();
    }
}
