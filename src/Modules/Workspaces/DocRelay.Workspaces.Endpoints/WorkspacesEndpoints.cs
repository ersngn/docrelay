using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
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

/// <summary>One <c>WorkspaceDirectoryEntry</c> (owner decision D-2, CR-W01-01): only the control-plane directory columns.</summary>
public sealed record WorkspaceDirectoryEntry(Guid Id, string Name, string Status, string Role, string Locale);

public sealed record WorkspaceDirectoryPage(IReadOnlyList<WorkspaceDirectoryEntry> Items, string? NextCursor);

/// <summary>
/// The W01 Workspaces routes under /api/v1 (ListWorkspaces, CreateWorkspace, GetWorkspace). All need the business session
/// (the pipeline's authorizers answer 401/403/404); CreateWorkspace is a CSRF-protected mutation with a required
/// <c>Idempotency-Key</c>. Workspace authority always comes from the current membership, never from the route id. Every
/// response is <c>no-store</c> (API pipeline). No route updates a workspace, its settings or memberships (W02–W04).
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
    }

    /// <summary>The concrete resource URI of a workspace (never a template).</summary>
    public static string Location(Guid workspaceId) => $"/api/v1/workspaces/{workspaceId:D}";

    /// <summary>
    /// Strong, opaque validator of the caller's representation: the workspace id, the registry version and the caller's
    /// membership version (the role is part of the representation). W02 must keep this composition (ADR-015 A9, D-23).
    /// </summary>
    public static string EntityTag(WorkspaceDetails workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        Span<byte> material = stackalloc byte[32];
        workspace.Id.TryWriteBytes(material[..16], bigEndian: true, out _);
        BinaryPrimitives.WriteInt64BigEndian(material[16..24], workspace.Version);
        BinaryPrimitives.WriteInt64BigEndian(material[24..], workspace.MembershipVersion);
        return $"\"{Convert.ToBase64String(SHA256.HashData(material)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}\"";
    }

    public static WorkspaceView View(WorkspaceDetails workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return new WorkspaceView(workspace.Id, workspace.Name, workspace.Status, workspace.Role, workspace.Locale, workspace.TimeZone,
            workspace.BillingCountry, workspace.Currency, workspace.Version.ToString(CultureInfo.InvariantCulture));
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
}
