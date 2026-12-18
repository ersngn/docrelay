using System.Globalization;
using System.Text.Json.Serialization;
using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.BuildingBlocks.Application.Concurrency;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.Templates.Application.Templates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DocRelay.Templates.Endpoints;

/// <summary>The <c>TemplateView</c> representation (openapi.yaml): an omitted description is absent, never <c>null</c>.</summary>
public sealed record TemplateView(
    Guid Id,
    string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description,
    string Status,
    Guid? LatestPublishedVersionId,
    string Version)
{
    public static TemplateView From(TemplateDetails d)
    {
        ArgumentNullException.ThrowIfNull(d);
        return new TemplateView(d.Id, d.Name, d.Description, d.Status, d.LatestPublishedVersionId, d.Version.ToString(CultureInfo.InvariantCulture));
    }

    public override string ToString() => $"{nameof(TemplateView)} {{ {Id} }}";
}

public sealed record TemplateViewPage(IReadOnlyList<TemplateView> Items, string? NextCursor);

/// <summary>
/// The twelve Templates routes under /api/v1: the nine of T02 (design §5, §8, §10, §20, §21, §22) and T03's publish, archive
/// and duplicate (design T03 §7, §14; ADR-022). All need the business session; writes are CSRF-protected by the pipeline.
/// Every request-body route checks the media type and the declared length before reading a byte; the eight field-carrying
/// routes (T02's six plus publish and duplicate) run the preliminary lookup (accounting only), the admission gate and
/// transaction slots; the gated reads verify before they materialize (VBM). Archive carries no field data and is not
/// gated. No route carries size or accepts metadata (SCAN-1); no middleware is added.
/// </summary>
public sealed class TemplatesEndpoints : IEndpointModule
{
    public const string RateLimitSection = "Templates:RateLimits";

    public string Name => "Templates";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var configuration = api.ServiceProvider.GetRequiredService<IConfiguration>();
        ClientRateLimit Limit(string operation, int permits) =>
            ClientRateLimit.From(configuration, $"{RateLimitSection}:{operation}", permits, TimeSpan.FromMinutes(1));

        var templates = api.MapGroup("/workspaces/{workspaceId:guid}/templates");
        templates.MapGet("", ListAsync).RequireClientRateLimit("ListTemplates", Limit("ListTemplates", 240));
        templates.MapPost("", CreateAsync).RequireIdempotencyKey().RequireClientRateLimit("CreateTemplate", Limit("CreateTemplate", 60));
        templates.MapGet("/{templateId:guid}", GetAsync).RequireClientRateLimit("GetTemplate", Limit("GetTemplate", 240));
        templates.MapPatch("/{templateId:guid}", UpdateMetadataAsync).RequireIfMatch()
            .RequireClientRateLimit("UpdateTemplateMetadata", Limit("UpdateTemplateMetadata", 60));
        templates.MapGet("/{templateId:guid}/versions", ListVersionsAsync).RequireClientRateLimit("ListTemplateVersions", Limit("ListTemplateVersions", 30));
        templates.MapGet("/{templateId:guid}/versions/{templateVersionId:guid}", GetVersionAsync)
            .RequireClientRateLimit("GetTemplateVersion", Limit("GetTemplateVersion", 240));
        templates.MapPost("/{templateId:guid}/draft", CreateDraftAsync).RequireIfMatch().RequireIdempotencyKey()
            .RequireClientRateLimit("CreateTemplateDraft", Limit("CreateTemplateDraft", 60));
        templates.MapGet("/{templateId:guid}/draft", GetDraftAsync).RequireClientRateLimit("GetTemplateDraft", Limit("GetTemplateDraft", 240));
        templates.MapPut("/{templateId:guid}/draft", ReplaceFieldsAsync).RequireIfMatch()
            .RequireClientRateLimit("ReplaceTemplateFields", Limit("ReplaceTemplateFields", 60));
        templates.MapPost("/{templateId:guid}/draft/publish", PublishAsync).RequireIfMatch().RequireTemplateIfMatch().RequireIdempotencyKey()
            .RequireClientRateLimit("PublishTemplate", Limit("PublishTemplate", 60));
        templates.MapPost("/{templateId:guid}/archive", ArchiveAsync).RequireIfMatch().RequireIdempotencyKey()
            .RequireClientRateLimit("ArchiveTemplate", Limit("ArchiveTemplate", 60));
        templates.MapPost("/{templateId:guid}/duplicate", DuplicateAsync).RequireIdempotencyKey()
            .RequireClientRateLimit("DuplicateTemplate", Limit("DuplicateTemplate", 60));
    }

    public static string Location(Guid workspaceId, Guid templateId) => $"/api/v1/workspaces/{workspaceId:D}/templates/{templateId:D}";

    // ---------- ungated routes ----------

    private static async Task<IResult> ListAsync(Guid workspaceId, string? limit, string? cursor, string? search, string? status, IDispatcher dispatcher, CancellationToken ct)
    {
        var page = PageQuery.Parse(limit, cursor);
        if (!page.IsSuccess)
        {
            return ApiProblem.Result(page.Error);
        }

        var result = await dispatcher.QueryAsync(new ListTemplatesQuery(workspaceId, page.Value, search, status), ct).ConfigureAwait(false);
        return result.IsSuccess
            ? TypedResults.Ok(new TemplateViewPage(result.Value.Items.Select(TemplateView.From).ToList(), result.Value.NextCursor))
            : TemplateGate.Problem(result.Error);
    }

    private static async Task<IResult> GetAsync(Guid workspaceId, Guid templateId, HttpContext http, IDispatcher dispatcher, CancellationToken ct) =>
        Single(http, await dispatcher.QueryAsync(new GetTemplateQuery(workspaceId, templateId), ct).ConfigureAwait(false), StatusCodes.Status200OK, null);

    private static async Task<IResult> UpdateMetadataAsync(Guid workspaceId, Guid templateId, HttpContext http, IDispatcher dispatcher)
    {
        if (TemplateBodies.CheckMediaType(http.Request) is { } mediaType)
        {
            return ApiProblem.Result(mediaType);
        }

        var body = await TemplateBodies.ReadMetadataBodyAsync(http, http.RequestServices.GetRequiredService<TemplateAdmissionOptions>(), TemplateGate.Logger(http)).ConfigureAwait(false);
        if (body.Aborted)
        {
            return Results.Empty;
        }

        if (body.Problem is { } problem)
        {
            return ApiProblem.Result(problem);
        }

        var envelope = TemplateBodies.ParseMetadata(body.Bytes);
        if (!envelope.IsSuccess)
        {
            return ApiProblem.Result(envelope.Error);
        }

        var e = envelope.Value;
        var result = await dispatcher.SendAsync(new UpdateTemplateMetadataCommand(
            workspaceId, templateId, Preconditions.Get(http), e.Name is not null, e.Name, e.DescriptionPresent, e.Description), http.RequestAborted).ConfigureAwait(false);
        return Single(http, result, StatusCodes.Status200OK, null);
    }

    /// <summary>
    /// archiveTemplate (design T03 §7): not gated (no field data); template If-Match; Idempotency-Key; no body (a body is never
    /// read). The fingerprint covers the operation, the route resource and the original If-Match (ADR-014 decision 4).
    /// </summary>
    private static async Task<IResult> ArchiveAsync(Guid workspaceId, Guid templateId, HttpContext http, IDispatcher dispatcher)
    {
        var command = new ArchiveTemplateCommand(workspaceId, templateId, Preconditions.Get(http),
            IdempotencyKeys.Create(http, ArchiveTemplateCommand.Operation, $"{workspaceId:D}/{templateId:D}", EmptyBody.Instance));
        return Single(http, await dispatcher.SendAsync(command, http.RequestAborted).ConfigureAwait(false), StatusCodes.Status200OK, null);
    }

    // ---------- gated writes ----------

    private static async Task<IResult> CreateAsync(Guid workspaceId, HttpContext http, IDispatcher dispatcher)
    {
        var gate = TemplateGate.From(http);
        if ((TemplateBodies.CheckMediaType(http.Request) ?? TemplateBodies.CheckDeclaredLength(http.Request)) is { } cheap)
        {
            return ApiProblem.Result(cheap);
        }

        var key = await gate.LookupAsync(workspaceId).ConfigureAwait(false);
        if (await gate.ReserveAsync(key, gate.Options.WriteReservationFor(http.Request.ContentLength)).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var body = await TemplateBodies.ReadFieldBodyAsync(http, gate.Options, gate.Log).ConfigureAwait(false);
        if (body.Aborted)
        {
            return Results.Empty;
        }

        if (body.Problem is { } problem)
        {
            return ApiProblem.Result(problem);
        }

        var parsed = TemplateBodies.ParseCreate(body.Bytes);
        if (!parsed.IsSuccess)
        {
            return ApiProblem.Result(parsed.Error);
        }

        var command = CreateTemplateCommand.Create(workspaceId, parsed.Value.Envelope, parsed.Value.Fields,
            http.Request.Headers[IdempotencyKeys.HeaderName].ToString(), Preconditions.Read(http.Request)?.IfMatch);
        var result = await gate.WithSlotAsync(key, SlotKind.Dispatch, ct => dispatcher.SendAsync(command, ct)).ConfigureAwait(false);
        return result.IsSuccess
            ? Single(http, result, StatusCodes.Status201Created, Location(workspaceId, result.Value.Id))
            : TemplateGate.Problem(result.Error);
    }

    private static async Task<IResult> ReplaceFieldsAsync(Guid workspaceId, Guid templateId, HttpContext http, IDispatcher dispatcher)
    {
        var gate = TemplateGate.From(http);
        if ((TemplateBodies.CheckMediaType(http.Request) ?? TemplateBodies.CheckDeclaredLength(http.Request)) is { } cheap)
        {
            return ApiProblem.Result(cheap);
        }

        var key = await gate.LookupAsync(workspaceId).ConfigureAwait(false);
        if (await gate.ReserveAsync(key, gate.Options.WriteReservationFor(http.Request.ContentLength)).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var body = await TemplateBodies.ReadFieldBodyAsync(http, gate.Options, gate.Log).ConfigureAwait(false);
        if (body.Aborted)
        {
            return Results.Empty;
        }

        if (body.Problem is { } problem)
        {
            return ApiProblem.Result(problem);
        }

        var fields = TemplateBodies.ParseReplace(body.Bytes);
        if (!fields.IsSuccess)
        {
            return ApiProblem.Result(fields.Error);
        }

        var command = new ReplaceTemplateFieldsCommand(workspaceId, templateId, Preconditions.Get(http), fields.Value);
        var result = await gate.WithSlotAsync(key, SlotKind.Dispatch, ct => dispatcher.SendAsync(command, ct)).ConfigureAwait(false);
        return result.IsSuccess
            ? TemplateEmission.Version(result.Value, StatusCodes.Status200OK, null, gate.Options, gate.Log)
            : TemplateGate.Problem(result.Error);
    }

    private static async Task<IResult> CreateDraftAsync(Guid workspaceId, Guid templateId, HttpContext http, IDispatcher dispatcher)
    {
        var gate = TemplateGate.From(http);
        var key = await gate.LookupAsync(workspaceId).ConfigureAwait(false);
        var measure = await gate.WithSlotAsync(key, SlotKind.Metadata,
            ct => dispatcher.QueryAsync(new MeasureTemplateVersionQuery(workspaceId, templateId, VersionPurpose.LatestPublished, null), ct)).ConfigureAwait(false);
        long size;
        if (measure.IsSuccess)
        {
            size = measure.Value.Size; // 0 when the template has no published version (the handler's 409)
        }
        else if (measure.Error.Code == ErrorCodes.InternalError)
        {
            // INTERNAL_ERROR from the measure (today only a source above S_max): the handler's 404 → 412 → 409 come first (§21.6,
            // code review Minor 2). Safe for any 500 here, not only S_max: the handler's own VBM load re-measures, refuses a
            // stored fault and grows before materializing anything, so the minimum is reserved (delta review n-1).
            size = 0;
        }
        else
        {
            return TemplateGate.Problem(measure.Error); // 404 (authorizer or no template), 403, 429/503 (slot), 503 (timeout)
        }

        // Authorized by the metadata query: keyed to the confirmed workspace (§22.4.1).
        var reservationKey = AccountingKey.Workspace(workspaceId);
        if (await gate.ReserveAsync(reservationKey, gate.Options.ReadReservation(size)).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var command = new CreateTemplateDraftCommand(workspaceId, templateId, Preconditions.Get(http),
            IdempotencyKeys.Create(http, "CreateTemplateDraft", $"{workspaceId:D}/{templateId:D}", EmptyBody.Instance));
        var result = await gate.WithSlotAsync(reservationKey, SlotKind.Dispatch, ct => dispatcher.SendAsync(command, ct)).ConfigureAwait(false);
        return result.IsSuccess
            ? TemplateEmission.Version(result.Value, StatusCodes.Status201Created, Location(workspaceId, templateId) + "/draft", gate.Options, gate.Log)
            : TemplateGate.Problem(result.Error);
    }

    /// <summary>
    /// publishTemplate (design T03 §7, §14; ADR-022): lookup → metadata slot → the authorized measure of the open draft (404/403
    /// only when not visible or not authorized; a visible template without an open draft measures as nothing, MAJOR-1) →
    /// admission R(S₀) → dispatch. Two preconditions: <c>If-Match</c> (draft tag) and <c>X-Template-If-Match</c> (template tag),
    /// both bound into the idempotency fingerprint (the template tag as the body-less operation's payload).
    /// </summary>
    private static async Task<IResult> PublishAsync(Guid workspaceId, Guid templateId, HttpContext http, IDispatcher dispatcher)
    {
        var gate = TemplateGate.From(http);
        var key = await gate.LookupAsync(workspaceId).ConfigureAwait(false);
        var measure = await gate.WithSlotAsync(key, SlotKind.Metadata,
            ct => dispatcher.QueryAsync(new MeasureTemplateVersionQuery(workspaceId, templateId, VersionPurpose.PublishDraft, null), ct)).ConfigureAwait(false);
        long size;
        if (measure.IsSuccess)
        {
            size = measure.Value.Size; // 0 when there is no open draft (the handler's 404, or the replay)
        }
        else if (measure.Error.Code == ErrorCodes.InternalError)
        {
            size = 0; // as createTemplateDraft: the handler's 404 → 412 → 409 and the replay come first; its VBM load re-measures
        }
        else
        {
            return TemplateGate.Problem(measure.Error);
        }

        var reservationKey = AccountingKey.Workspace(workspaceId);
        if (await gate.ReserveAsync(reservationKey, gate.Options.ReadReservation(size)).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var templateIfMatch = TemplatePreconditions.Get(http);
        var command = new PublishTemplateCommand(workspaceId, templateId, Preconditions.Get(http), templateIfMatch,
            IdempotencyKeys.Create(http, PublishTemplateCommand.Operation, $"{workspaceId:D}/{templateId:D}", new PublishPayload(templateIfMatch.IfMatch)));
        var result = await gate.WithSlotAsync(reservationKey, SlotKind.Dispatch, ct => dispatcher.SendAsync(command, ct)).ConfigureAwait(false);
        return result.IsSuccess
            ? TemplateEmission.Version(result.Value, StatusCodes.Status200OK, null, gate.Options, gate.Log)
            : TemplateGate.Problem(result.Error);
    }

    /// <summary>
    /// duplicateTemplate (design T03 §7, §14.5): lookup → metadata slot → the authorized measure of the source's latest revision
    /// (OD-T03-2) → admission R(S₀) → dispatch. No If-Match; the fingerprint covers the operation and the source.
    /// </summary>
    private static async Task<IResult> DuplicateAsync(Guid workspaceId, Guid templateId, HttpContext http, IDispatcher dispatcher)
    {
        var gate = TemplateGate.From(http);
        var key = await gate.LookupAsync(workspaceId).ConfigureAwait(false);
        var measure = await gate.WithSlotAsync(key, SlotKind.Metadata,
            ct => dispatcher.QueryAsync(new MeasureTemplateVersionQuery(workspaceId, templateId, VersionPurpose.LatestRevision, null), ct)).ConfigureAwait(false);
        VersionMeasure? verified;
        if (measure.IsSuccess)
        {
            verified = measure.Value;
        }
        else if (measure.Error.Code == ErrorCodes.InternalError)
        {
            verified = null; // above S_max: the replay comes first; a fresh execution re-measures and answers the stored fault
        }
        else
        {
            return TemplateGate.Problem(measure.Error);
        }

        var reservationKey = AccountingKey.Workspace(workspaceId);
        if (await gate.ReserveAsync(reservationKey, gate.Options.ReadReservation(verified?.Size ?? 0)).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var command = new DuplicateTemplateCommand(workspaceId, templateId, verified,
            IdempotencyKeys.Create(http, DuplicateTemplateCommand.Operation, $"{workspaceId:D}/{templateId:D}", EmptyBody.Instance));
        var result = await gate.WithSlotAsync(reservationKey, SlotKind.Dispatch, ct => dispatcher.SendAsync(command, ct)).ConfigureAwait(false);
        return result.IsSuccess
            ? Single(http, result, StatusCodes.Status201Created, Location(workspaceId, result.Value.Id))
            : TemplateGate.Problem(result.Error);
    }

    // ---------- gated reads ----------

    private static Task<IResult> GetDraftAsync(Guid workspaceId, Guid templateId, HttpContext http, IDispatcher dispatcher) =>
        ReadVersionAsync(workspaceId, templateId, VersionPurpose.Draft, null, http, dispatcher);

    private static Task<IResult> GetVersionAsync(Guid workspaceId, Guid templateId, Guid templateVersionId, HttpContext http, IDispatcher dispatcher) =>
        ReadVersionAsync(workspaceId, templateId, VersionPurpose.ById, templateVersionId, http, dispatcher);

    /// <summary>
    /// A single-version read (design §21.4.4): lookup → metadata slot → authorized size statement (404/403/500) → admission
    /// R(S₀) keyed by the authorized workspace → load slot → VBM load → stream.
    /// </summary>
    private static async Task<IResult> ReadVersionAsync(
        Guid workspaceId, Guid templateId, VersionPurpose purpose, Guid? versionId, HttpContext http, IDispatcher dispatcher)
    {
        var gate = TemplateGate.From(http);
        var key = await gate.LookupAsync(workspaceId).ConfigureAwait(false);
        var measure = await gate.WithSlotAsync(key, SlotKind.Metadata,
            ct => dispatcher.QueryAsync(new MeasureTemplateVersionQuery(workspaceId, templateId, purpose, versionId), ct)).ConfigureAwait(false);
        if (!measure.IsSuccess)
        {
            return TemplateGate.Problem(measure.Error);
        }

        var workspace = AccountingKey.Workspace(workspaceId);
        if (await gate.ReserveAsync(workspace, gate.Options.ReadReservation(measure.Value.Size)).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var loaded = await gate.WithSlotAsync(workspace, SlotKind.Dispatch,
            ct => dispatcher.QueryAsync(new LoadTemplateVersionQuery(workspaceId, templateId, purpose, measure.Value), ct)).ConfigureAwait(false);
        return loaded.IsSuccess
            ? TemplateEmission.Version(loaded.Value, StatusCodes.Status200OK, null, gate.Options, gate.Log)
            : TemplateGate.Problem(loaded.Error);
    }

    /// <summary>
    /// listTemplateVersions (design §10.3, §21.5 D): the authorized metadata query (ids, counters, sizes, cursor) → admission
    /// R(largest) → verification pass (each version loaded and discarded in its own slot, under T_pre_max; any failure is
    /// still a status) → emission pass (each version loaded again, emitted and flushed; a change aborts).
    /// </summary>
    private static async Task<IResult> ListVersionsAsync(Guid workspaceId, Guid templateId, string? limit, string? cursor, HttpContext http, IDispatcher dispatcher)
    {
        var page = PageQuery.Parse(limit, cursor);
        if (!page.IsSuccess)
        {
            return ApiProblem.Result(page.Error);
        }

        var gate = TemplateGate.From(http);
        var key = await gate.LookupAsync(workspaceId).ConfigureAwait(false);
        var measures = await gate.WithSlotAsync(key, SlotKind.Metadata,
            ct => dispatcher.QueryAsync(new ListTemplateVersionMeasuresQuery(workspaceId, templateId, page.Value), ct)).ConfigureAwait(false);
        if (!measures.IsSuccess)
        {
            return TemplateGate.Problem(measures.Error);
        }

        var items = measures.Value.Items;
        var workspace = AccountingKey.Workspace(workspaceId);
        var largest = items.Count == 0 ? 0 : items.Max(static m => m.Size);
        if (await gate.ReserveAsync(workspace, gate.Options.ReadReservation(largest)).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        Task<Result<TemplateVersionDetails>> LoadAsync(VersionMeasure m, bool exact, CancellationToken ct) =>
            gate.WithSlotAsync(workspace, SlotKind.Dispatch,
                inner => dispatcher.QueryAsync(new LoadTemplateVersionQuery(workspaceId, templateId, VersionPurpose.PublishedItem, m, exact), inner), ct);

        var verifiedItems = new List<VersionMeasure>(items.Count);

        using (var preHeader = new CancellationTokenSource(gate.Options.PreHeaderDeadline))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, preHeader.Token))
        {
            foreach (var item in items)
            {
                Result<TemplateVersionDetails> verified;
                try
                {
                    verified = await LoadAsync(item, exact: false, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (preHeader.IsCancellationRequested && !http.RequestAborted.IsCancellationRequested)
                {
                    return TemplateGate.Problem(TemplateVersionLoader.Unavailable); // pre-header deadline: 503 before any byte
                }

                if (!verified.IsSuccess)
                {
                    return TemplateGate.Problem(verified.Error); // nothing written yet: the documented status
                }

                // The emission pass is conditioned on the counter this pass verified (the VBM loop may have moved it; the
                // reservation already covers that size, it never shrinks).
                verifiedItems.Add(item with { Counter = verified.Value.Version });
            }
        }

        return TemplateEmission.Page(verifiedItems, measures.Value.NextCursor, (m, ct) => LoadAsync(m, exact: true, ct), gate.Options, gate.Log);
    }

    private static IResult Single(HttpContext http, Result<TemplateDetails> result, int status, string? location)
    {
        if (!result.IsSuccess)
        {
            return TemplateGate.Problem(result.Error);
        }

        Preconditions.SetEntityTag(http.Response, result.Value.EntityTag);
        var view = TemplateView.From(result.Value);
        return status == StatusCodes.Status201Created ? TypedResults.Created(location, view) : TypedResults.Ok(view);
    }

    private sealed record EmptyBody
    {
        public static EmptyBody Instance { get; } = new();
    }

    /// <summary>publishTemplate's idempotent payload (ADR-022 decision 3): the original template precondition.</summary>
    private sealed record PublishPayload(string TemplateIfMatch);
}

/// <summary>
/// <c>X-Template-If-Match</c> (ADR-022): the template tag that publishTemplate requires in addition to <c>If-Match</c>. The
/// same rules as <see cref="Preconditions"/>: missing, empty or containing <c>*</c> → 428 at the endpoint filters; otherwise the
/// joined, trimmed raw value is compared exactly in the handler (anything but the current template tag → 412).
/// </summary>
public static class TemplatePreconditions
{
    public const string HeaderName = "X-Template-If-Match";

    public static Precondition? Read(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var values = request.Headers[HeaderName];
        if (values.Count == 0)
        {
            return null;
        }

        var raw = string.Join(", ", values.ToArray()).Trim();
        var isWildcard = raw.Split(',').Any(static part => part.Trim() == "*");
        return raw.Length == 0 || isWildcard ? null : new Precondition(raw);
    }

    public static Precondition Get(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Read(context.Request) ?? throw new InvalidOperationException("RequireTemplateIfMatch() is missing on this endpoint.");
    }

    public static TBuilder RequireTemplateIfMatch<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddEndpointFilter(static async (context, next) =>
            Read(context.HttpContext.Request) is null
                ? ApiProblem.Result(ErrorCodes.PreconditionRequired)
                : await next(context).ConfigureAwait(false));
        return builder;
    }
}

/// <summary>
/// The endpoint side of admission (design §10.8, §21.4.5, §22): the principal digest, the coalesced lookup, the byte
/// reservation (owned by the request: <c>RegisterForDispose</c>, released exactly once when the request ends) and
/// transaction slots (returned when the dispatch returns). Refusals map by OD-T02-2: own limits 429, shared capacity 503,
/// both with <c>Retry-After</c>.
/// </summary>
internal sealed class TemplateGate(
    HttpContext http, IResourceAdmission admission, IMembershipLookupCoalescer lookups, IAdmissionContext context, ICurrentActor actor,
    TemplateAdmissionOptions options, ILogger log)
{
    public TemplateAdmissionOptions Options => options;

    public ILogger Log => log;

    private string Principal => IdempotencyScope.DigestActor(actor);

    public static TemplateGate From(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var s = http.RequestServices;
        return new TemplateGate(http, s.GetRequiredService<IResourceAdmission>(), s.GetRequiredService<IMembershipLookupCoalescer>(),
            s.GetRequiredService<IAdmissionContext>(), s.GetRequiredService<ICurrentActor>(), s.GetRequiredService<TemplateAdmissionOptions>(),
            Logger(http));
    }

    public static ILogger Logger(HttpContext http) =>
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("DocRelay.Templates.Endpoints");

    /// <summary>The preliminary lookup (OD-T02-17): the accounting key only; never a status.</summary>
    public ValueTask<AccountingKey> LookupAsync(Guid workspaceId) =>
        admission.IsConfigured(TemplateAdmissionOptions.Pool)
            ? lookups.ResolveAsync(Principal, workspaceId, TemplateMembershipLookup.For(workspaceId), http.RequestAborted)
            : ValueTask.FromResult(AccountingKey.Unattributed); // the route fails closed (503) without a control-plane query (code review nit)

    public async Task<IResult?> ReserveAsync(AccountingKey key, long bytes)
    {
        if (!admission.IsConfigured(TemplateAdmissionOptions.Pool))
        {
            return Problem(TemplateVersionLoader.Unavailable); // no approved configuration: fail closed
        }

        var (outcome, reservation) = await admission.AcquireAsync(
            new AdmissionRequest(TemplateAdmissionOptions.Pool, Principal, key, Math.Max(1, bytes)), http.RequestAborted).ConfigureAwait(false);
        if (outcome == AdmissionOutcome.Granted)
        {
            http.Response.RegisterForDispose(reservation!);
            context.Current = reservation;
            return null;
        }

        return outcome == AdmissionOutcome.Cancelled ? Results.Empty : Problem(Refusal(outcome));
    }

    public async Task<Result<T>> WithSlotAsync<T>(AccountingKey key, SlotKind kind, Func<CancellationToken, Task<Result<T>>> work, CancellationToken? token = null)
    {
        ArgumentNullException.ThrowIfNull(work);
        var ct = token ?? http.RequestAborted;
        if (!admission.IsConfigured(TemplateAdmissionOptions.Pool))
        {
            return TemplateVersionLoader.Unavailable;
        }

        var (outcome, slot) = await admission.AcquireTransactionSlotAsync(TemplateAdmissionOptions.Pool, Principal, key, kind, ct).ConfigureAwait(false);
        if (outcome == AdmissionOutcome.Cancelled)
        {
            throw new OperationCanceledException(ct); // a gone client: no response, as a cancelled reservation wait (code review nit)
        }

        if (outcome != AdmissionOutcome.Granted)
        {
            return Refusal(outcome);
        }

        using (slot)
        {
            return await work(ct).ConfigureAwait(false);
        }
    }

    public static Error Refusal(AdmissionOutcome outcome) =>
        outcome == AdmissionOutcome.RejectedOwnCap ? TemplateVersionLoader.RateLimited : TemplateVersionLoader.Unavailable;

    /// <summary>A problem result; 429 and 503 carry <c>Retry-After</c> (the bounded wait rounded up, §10.10).</summary>
    public static IResult Problem(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error.Code is ErrorCodes.RateLimited or ErrorCodes.ServiceUnavailable ? new RetryAfterResult(ApiProblem.Result(error)) : ApiProblem.Result(error);
    }

    private sealed class RetryAfterResult(IResult inner) : IResult, IStatusCodeHttpResult
    {
        public int? StatusCode => (inner as IStatusCodeHttpResult)?.StatusCode;

        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            var seconds = httpContext.RequestServices.GetRequiredService<TemplateAdmissionOptions>().RetryAfterSeconds;
            httpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            return inner.ExecuteAsync(httpContext);
        }
    }
}
