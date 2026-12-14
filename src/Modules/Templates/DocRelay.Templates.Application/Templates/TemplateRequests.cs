using DocRelay.BuildingBlocks.Application.Concurrency;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Security;

namespace DocRelay.Templates.Application.Templates;

/// <summary>Representation identity (API guide §3, design §8): strong ETags per kind; a template and a version never share a tag.</summary>
public static class TemplateTags
{
    public const string TemplateType = "template";
    public const string VersionType = "template-version";

    public static string ForTemplate(Guid id, long version) => EntityTag.For(TemplateType, id, ActorAudience.Business, "v1", version);

    public static string ForVersion(Guid id, long version) => EntityTag.For(VersionType, id, ActorAudience.Business, "v1", version);
}

/// <summary>The <c>TemplateView</c> data (design §6.7): the description is the open draft's, else the latest published version's.</summary>
public sealed record TemplateDetails(
    Guid Id, string Name, string? Description, string Status, Guid? LatestPublishedVersionId, long Version, DateTimeOffset UpdatedAt)
{
    public string EntityTag => TemplateTags.ForTemplate(Id, Version);

    public override string ToString() => $"{nameof(TemplateDetails)} {{ {Id} }}";
}

/// <summary>
/// The <c>TemplateVersionView</c> data. <see cref="CanonicalFields"/> are canonical <c>FieldInput</c> JSON strings in position
/// order: codec output on a write, stored-reader output on a read (O-ALL-1, O-T02-9). Emitted as raw JSON values.
/// </summary>
public sealed record TemplateVersionDetails(Guid Id, Guid TemplateId, int Revision, bool Published, long Version, IReadOnlyList<string> CanonicalFields)
{
    public string EntityTag => TemplateTags.ForVersion(Id, Version);

    public override string ToString() => $"{nameof(TemplateVersionDetails)} {{ {Id} }}";
}

/// <summary>Which version a measure or load addresses (design §21.4.4).</summary>
public enum VersionPurpose
{
    /// <summary>getTemplateDraft: the open draft; <c>templates.write</c>.</summary>
    Draft,

    /// <summary>getTemplateVersion: any revision by id; a draft additionally needs <c>templates.write</c> (OD-T02-8).</summary>
    ById,

    /// <summary>listTemplateVersions items: published revisions only.</summary>
    PublishedItem,

    /// <summary>createTemplateDraft before dispatch: the latest published version (the pointer); <c>templates.write</c>.</summary>
    LatestPublished,
}

/// <summary>
/// The size statement's answer (VBM rule 3): the version, its counter, its emitted size S (computed, never stored) and the
/// members the callers need. Never field data.
/// </summary>
public sealed record VersionMeasure(Guid VersionId, Guid TemplateId, int Revision, bool IsDraft, long Counter, long Size, DateTimeOffset? PublishedAt)
{
    /// <summary>createTemplateDraft's measure of a visible template that has no published version (size 0; the handler answers 409).</summary>
    public static VersionMeasure None(Guid templateId) => new(Guid.Empty, templateId, 0, false, 0, 0, null);

    public override string ToString() => $"{nameof(VersionMeasure)} {{ {VersionId} }}";
}

/// <summary>The metadata members of a body, as parsed by the endpoint (shape and JSON types only; presence-aware).</summary>
public sealed record TemplateEnvelope(string? Name, bool DescriptionPresent, string? Description)
{
    public override string ToString() => $"{nameof(TemplateEnvelope)} {{ redacted }}";
}

/// <summary>ListTemplates (<c>templates.read</c>): archived excluded unless <c>status=archived</c>.</summary>
public sealed record ListTemplatesQuery(Guid WorkspaceId, PageRequest Page, string? Search, string? Status) : IQuery<Page<TemplateDetails>>
{
    public override string ToString() => $"{nameof(ListTemplatesQuery)} {{ redacted }}";
}

/// <summary>GetTemplate (<c>templates.read</c>).</summary>
public sealed record GetTemplateQuery(Guid WorkspaceId, Guid TemplateId) : IQuery<TemplateDetails>;

/// <summary>
/// CreateTemplate (<c>templates.write</c>; Idempotency-Key). <see cref="FieldsJson"/> is the exact <c>fields</c> value over the
/// request's own body buffer (T01 §5.3 step 1), held for the request's lifetime. The fingerprint is deferred (ADR-021,
/// accepted): the validator fills <see cref="FingerprintSlot"/>.
/// <para><see cref="FingerprintIfMatch"/> is the original <c>If-Match</c> as the eager path normalizes it
/// (<c>Preconditions.Read(request)?.IfMatch ?? ""</c>, ADR-021 decision 4 field 4).</para>
/// </summary>
public sealed record CreateTemplateCommand : ICommand<TemplateDetails>, IDeferredFingerprintCommand
{
    public const string Operation = "CreateTemplate";

    private CreateTemplateCommand(
        Guid workspaceId, TemplateEnvelope envelope, ReadOnlyMemory<byte> fieldsJson, FingerprintSlot slot, IdempotencyRequest idempotency,
        string fingerprintIfMatch)
    {
        WorkspaceId = workspaceId;
        Envelope = envelope;
        FieldsJson = fieldsJson;
        FingerprintSlot = slot;
        Idempotency = idempotency;
        FingerprintIfMatch = fingerprintIfMatch;
    }

    public Guid WorkspaceId { get; }

    public TemplateEnvelope Envelope { get; }

    public ReadOnlyMemory<byte> FieldsJson { get; }

    /// <summary>The same slot the <see cref="Idempotency"/> request reads (created together by <see cref="Create"/>).</summary>
    public FingerprintSlot FingerprintSlot { get; }

    public IdempotencyRequest Idempotency { get; }

    public string FingerprintIfMatch { get; }

    /// <summary>Creates the command with one slot shared by the command (validator writes) and its idempotency request (behavior reads).</summary>
    public static CreateTemplateCommand Create(Guid workspaceId, TemplateEnvelope envelope, ReadOnlyMemory<byte> fieldsJson, string idempotencyKey, string? ifMatch)
    {
        var slot = new FingerprintSlot();
        return new CreateTemplateCommand(workspaceId, envelope, fieldsJson, slot, new IdempotencyRequest(Operation, idempotencyKey, slot), ifMatch ?? "");
    }

    public override string ToString() => $"{nameof(CreateTemplateCommand)} {{ redacted }}";
}

/// <summary>UpdateTemplateMetadata (PATCH, <c>templates.write</c>; template If-Match).</summary>
public sealed record UpdateTemplateMetadataCommand(Guid WorkspaceId, Guid TemplateId, Precondition IfMatch, bool NamePresent, string? Name, bool DescriptionPresent, string? Description)
    : ICommand<TemplateDetails>
{
    public override string ToString() => $"{nameof(UpdateTemplateMetadataCommand)} {{ redacted }}";
}

/// <summary>ReplaceTemplateFields (PUT draft, <c>templates.write</c>; draft If-Match).</summary>
public sealed record ReplaceTemplateFieldsCommand(Guid WorkspaceId, Guid TemplateId, Precondition IfMatch, ReadOnlyMemory<byte> FieldsJson)
    : ICommand<TemplateVersionDetails>
{
    public override string ToString() => $"{nameof(ReplaceTemplateFieldsCommand)} {{ redacted }}";
}

/// <summary>CreateTemplateDraft (POST draft, <c>templates.write</c>; template If-Match; Idempotency-Key; no body).</summary>
public sealed record CreateTemplateDraftCommand(Guid WorkspaceId, Guid TemplateId, Precondition IfMatch, IdempotencyRequest Idempotency)
    : ICommand<TemplateVersionDetails>, IIdempotentCommand
{
    public override string ToString() => $"{nameof(CreateTemplateDraftCommand)} {{ redacted }}";
}

/// <summary>The authorized metadata query of a gated read (design §10.3): the size statement, before admission.</summary>
public sealed record MeasureTemplateVersionQuery(Guid WorkspaceId, Guid TemplateId, VersionPurpose Purpose, Guid? VersionId) : IQuery<VersionMeasure>;

/// <summary>The authorized load of a gated read after admission (VBM, design §21.4.4).</summary>
/// <summary>
/// A gated version load from a verified measure. <paramref name="Exact"/>: the emission pass of <c>listTemplateVersions</c>
/// (design §21.4.4): conditioned on the counter the verification pass verified, with no re-measure; a mismatch is a change
/// between the passes and fails (the endpoint aborts the connection).
/// </summary>
public sealed record LoadTemplateVersionQuery(Guid WorkspaceId, Guid TemplateId, VersionPurpose Purpose, VersionMeasure Verified, bool Exact = false)
    : IQuery<TemplateVersionDetails>;

/// <summary>listTemplateVersions' metadata query: the page's published versions with counters and sizes, and the cursor.</summary>
public sealed record ListTemplateVersionMeasuresQuery(Guid WorkspaceId, Guid TemplateId, PageRequest Page) : IQuery<Page<VersionMeasure>>;
