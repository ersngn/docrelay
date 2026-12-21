using System.Globalization;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.Workspaces.Application;
using DocRelay.Workspaces.Application.Bootstrap;
using DocRelay.Workspaces.Application.Directory;
using DocRelay.Workspaces.Application.Workspaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Workspaces.Endpoints;

/// <summary>The <c>WorkspaceCreate</c> body; unknown members are rejected by the API JSON options.</summary>
public sealed record CreateWorkspaceRequest(string? Name, string? BillingCountry, string? Locale, string? TimeZone)
{
    public override string ToString() => $"{nameof(CreateWorkspaceRequest)} {{ redacted }}";
}

/// <summary>The <c>WorkspaceView</c> representation (openapi.yaml); <c>version</c> is a decimal string (API guide §2).</summary>
public sealed record WorkspaceView(
    Guid Id, string Name, string Status, string Role, string Locale, string TimeZone, string BillingCountry, string Currency, string Version);

/// <summary>
/// The <c>SettingsView</c> representation (openapi.yaml, ADR-023): <c>defaultReminderPolicyId</c> and <c>retentionDays</c> are
/// required and nullable (null = not configured; written as JSON null, never omitted); <c>version</c> is a decimal string.
/// </summary>
public sealed record SettingsView(Guid WorkspaceId, string DefaultAccessPolicy, Guid? DefaultReminderPolicyId, int? RetentionDays, string Version);

/// <summary>One <c>WorkspaceDirectoryEntry</c> (owner decision D-2, CR-W01-01): only the control-plane directory columns.</summary>
public sealed record WorkspaceDirectoryEntry(Guid Id, string Name, string Status, string Role, string Locale);

public sealed record WorkspaceDirectoryPage(IReadOnlyList<WorkspaceDirectoryEntry> Items, string? NextCursor);

/// <summary>
/// The Workspaces routes under /api/v1: W01 ListWorkspaces, CreateWorkspace, GetWorkspace; W02 UpdateWorkspace,
/// GetWorkspaceSettings, UpdateWorkspaceSettings (design W02.md, ADR-023). All need the business session (the pipeline's
/// authorizers answer 401/403/404); the mutations are CSRF-protected; CreateWorkspace requires <c>Idempotency-Key</c>; the two
/// PATCHes require <c>If-Match</c> (428 when missing or <c>*</c>) and a strict body (<see cref="WorkspaceBodies"/>, 400).
/// Workspace authority always comes from the current membership, never from the route id. Every response is <c>no-store</c>
/// (API pipeline). No route changes memberships (W03–W04) or the billing country and currency (billing flow).
/// </summary>
public sealed class WorkspacesEndpoints : IEndpointModule
{
    public const string RateLimitSection = "Workspaces:RateLimits";

    public string Name => "Workspaces";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var configuration = api.ServiceProvider.GetRequiredService<IConfiguration>();
        ClientRateLimit Limit(string operation, int permits, TimeSpan window) =>
            ClientRateLimit.From(configuration, $"{RateLimitSection}:{operation}", permits, window);

        var workspaces = api.MapGroup("/workspaces");

        workspaces.MapGet("", ListAsync)
            .RequireClientRateLimit("ListWorkspaces", Limit("ListWorkspaces", 120, TimeSpan.FromMinutes(1)));

        // The durable per-user limit (10 new reservations per 24 h, D-7) is enforced in phase A; this per-client limit only
        // bounds request volume per replica.
        workspaces.MapPost("", CreateAsync)
            .RequireIdempotencyKey()
            .RequireClientRateLimit("CreateWorkspace", Limit("CreateWorkspace", 20, TimeSpan.FromMinutes(1)));

        workspaces.MapGet("/{workspaceId:guid}", GetAsync)
            .RequireClientRateLimit("GetWorkspace", Limit("GetWorkspace", 240, TimeSpan.FromMinutes(1)));

        workspaces.MapPatch("/{workspaceId:guid}", UpdateAsync).RequireIfMatch()
            .RequireClientRateLimit("UpdateWorkspace", Limit("UpdateWorkspace", 60, TimeSpan.FromMinutes(1)));

        workspaces.MapGet("/{workspaceId:guid}/settings", GetSettingsAsync)
            .RequireClientRateLimit("GetWorkspaceSettings", Limit("GetWorkspaceSettings", 240, TimeSpan.FromMinutes(1)));

        workspaces.MapPatch("/{workspaceId:guid}/settings", UpdateSettingsAsync).RequireIfMatch()
            .RequireClientRateLimit("UpdateWorkspaceSettings", Limit("UpdateWorkspaceSettings", 60, TimeSpan.FromMinutes(1)));

        // U01 (CR-U01-01, OD-U01-8): the workspace's audit activity through the Audit read port; Owner and Admin until K01.
        workspaces.MapGet("/{workspaceId:guid}/activity", ListActivityAsync)
            .RequireClientRateLimit("ListActivity", Limit("ListActivity", 120, TimeSpan.FromMinutes(1)));
    }

    /// <summary>The concrete resource URI of a workspace (never a template).</summary>
    public static string Location(Guid workspaceId) => $"/api/v1/workspaces/{workspaceId:D}";

    /// <summary>
    /// Strong, opaque validator of the caller's representation (<see cref="WorkspaceTags"/>): the registry version and the
    /// caller's membership id and version (the role is part of the representation). ADR-023 (OD-W02-6) supersedes the W01
    /// composition (ADR-015 A9, D-23); every producing path (create, get, update) and the If-Match comparison use this one.
    /// </summary>
    public static string EntityTag(WorkspaceDetails workspace) => WorkspaceTags.For(workspace);

    public static WorkspaceView View(WorkspaceDetails workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return new WorkspaceView(workspace.Id, workspace.Name, workspace.Status, workspace.Role, workspace.Locale, workspace.TimeZone,
            workspace.BillingCountry, workspace.Currency, workspace.Version.ToString(CultureInfo.InvariantCulture));
    }

    public static SettingsView View(SettingsDetails settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new SettingsView(settings.WorkspaceId, settings.DefaultAccessPolicy, settings.DefaultReminderPolicyId, settings.RetentionDays,
            settings.Version.ToString(CultureInfo.InvariantCulture));
    }

    private static async Task<IResult> ListAsync(string? limit, string? cursor, IDispatcher dispatcher, CancellationToken ct)
    {
        var page = PageQuery.Parse(limit, cursor);
        if (!page.IsSuccess)
        {
            return ApiProblem.Result(page.Error);
        }

        var result = await dispatcher.QueryAsync(new ListWorkspacesQuery(page.Value), ct).ConfigureAwait(false);
        return result.ToHttpResult(static p => TypedResults.Ok(new WorkspaceDirectoryPage(
            p.Items.Select(static e => new WorkspaceDirectoryEntry(e.Id, e.Name, e.Status, e.Role, e.Locale)).ToList(), p.NextCursor)));
    }

    private static async Task<IResult> ListActivityAsync(
        Guid workspaceId, string? limit, string? cursor, string? collectionId, string? resourceId, string? from, string? to,
        [Microsoft.AspNetCore.Mvc.FromQuery(Name = "action")] string? actionCode, IDispatcher dispatcher, CancellationToken ct)
    {
        var page = PageQuery.Parse(limit, cursor);
        if (!page.IsSuccess)
        {
            return ApiProblem.Result(page.Error);
        }

        var result = await dispatcher.QueryAsync(
            new Application.Activity.ListActivityQuery(workspaceId, page.Value, collectionId, resourceId, from, to, actionCode), ct).ConfigureAwait(false);
        return result.ToHttpResult(static p => TypedResults.Ok(new AuditViewPage(p.Items.Select(static i => new AuditView(
            i.Id, i.ActorType, i.ActorId, i.Action, i.ResourceType, i.ResourceId, i.OccurredAt, i.Outcome, i.CorrelationId, i.ReasonCode)).ToList(),
            p.NextCursor)));
    }

    private static async Task<IResult> CreateAsync(CreateWorkspaceRequest body, HttpContext http, IDispatcher dispatcher, CancellationToken ct)
    {
        var key = http.Request.Headers[IdempotencyKeys.HeaderName].ToString();
        var command = new CreateWorkspaceCommand(body.Name, body.BillingCountry, body.Locale, body.TimeZone, key);
        var result = await dispatcher.SendAsync(command, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            // 429 (the per-user creation limit) and the retryable 409 OPERATION_IN_PROGRESS tell the client when to retry; a
            // permanent 409 IDEMPOTENCY_CONFLICT never does (D-23).
            if (result.Error.Code is ErrorCodes.RateLimited or ErrorCodes.OperationInProgress
                && http.RequestServices.GetRequiredService<WorkspaceBootstrapState>().RetryAfter is { } delay)
            {
                http.Response.Headers.RetryAfter = Math.Ceiling(delay.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            }

            return ApiProblem.Result(result.Error);
        }

        var workspace = result.Value.Workspace;
        Preconditions.SetEntityTag(http.Response, EntityTag(workspace));
        return TypedResults.Created(Location(workspace.Id), View(workspace));
    }

    private static async Task<IResult> GetAsync(Guid workspaceId, HttpContext http, IDispatcher dispatcher, CancellationToken ct)
    {
        var result = await dispatcher.QueryAsync(new GetWorkspaceQuery(workspaceId), ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return ApiProblem.Result(result.Error);
        }

        Preconditions.SetEntityTag(http.Response, EntityTag(result.Value));
        return TypedResults.Ok(View(result.Value));
    }

    private static async Task<IResult> UpdateAsync(Guid workspaceId, HttpContext http, IDispatcher dispatcher, CancellationToken ct)
    {
        var body = await WorkspaceBodies.ReadWorkspaceAsync(http, ct).ConfigureAwait(false);
        if (!body.IsSuccess)
        {
            return ApiProblem.Result(body.Error);
        }

        var input = new WorkspacePatchInput(body.Value.Name, body.Value.Locale, body.Value.TimeZone);
        var result = await dispatcher.SendAsync(new UpdateWorkspaceCommand(workspaceId, Preconditions.Get(http), input), ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return ApiProblem.Result(result.Error);
        }

        Preconditions.SetEntityTag(http.Response, EntityTag(result.Value));
        return TypedResults.Ok(View(result.Value));
    }

    private static async Task<IResult> GetSettingsAsync(Guid workspaceId, HttpContext http, IDispatcher dispatcher, CancellationToken ct) =>
        Settings(http, await dispatcher.QueryAsync(new GetWorkspaceSettingsQuery(workspaceId), ct).ConfigureAwait(false));

    private static async Task<IResult> UpdateSettingsAsync(Guid workspaceId, HttpContext http, IDispatcher dispatcher, CancellationToken ct)
    {
        var body = await WorkspaceBodies.ReadSettingsAsync(http, ct).ConfigureAwait(false);
        if (!body.IsSuccess)
        {
            return ApiProblem.Result(body.Error);
        }

        var b = body.Value;
        var input = new SettingsPatchInput(b.DefaultAccessPolicy, b.DefaultReminderPolicyPresent, b.DefaultReminderPolicyId);
        return Settings(http, await dispatcher.SendAsync(new UpdateWorkspaceSettingsCommand(workspaceId, Preconditions.Get(http), input), ct)
            .ConfigureAwait(false));
    }

    private static IResult Settings(HttpContext http, Result<SettingsDetails> result)
    {
        if (!result.IsSuccess)
        {
            return ApiProblem.Result(result.Error);
        }

        Preconditions.SetEntityTag(http.Response, WorkspaceTags.For(result.Value));
        return TypedResults.Ok(View(result.Value));
    }
}
