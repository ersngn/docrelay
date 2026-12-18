namespace DocRelay.Templates.Domain.Templates;

/// <summary>Template and version states (<c>TemplateStatus</c>, openapi.yaml). T02 creates only drafts; T03 publishes.</summary>
public static class TemplateStatus
{
    public const string Draft = "draft";
    public const string Published = "published";
    public const string Archived = "archived";

    public static bool IsKnown(string? status) => status is Draft or Published or Archived;
}

/// <summary>
/// The template aggregate root (design §6.5): workspace-wide (OD-T02-1), named, with a state and a representation version
/// that changes only when <c>TemplateView</c> changes (a rename, or a description change, design §6.7). The description
/// itself lives on the draft revision (OD-T02-13 M1). Framework-independent; rules are explicit methods.
/// </summary>
public sealed class Template
{
    private Template(
        Guid id, Guid workspaceId, string name, string status, Guid? currentPublishedVersionId, long version, DateTimeOffset createdAt,
        DateTimeOffset updatedAt)
    {
        Id = id;
        WorkspaceId = workspaceId;
        Name = name;
        Status = status;
        CurrentPublishedVersionId = currentPublishedVersionId;
        Version = version;
        CreatedAt = createdAt;
        UpdatedAt = updatedAt;
    }

    public Guid Id { get; }

    public Guid WorkspaceId { get; }

    public string Name { get; }

    public string Status { get; }

    public Guid? CurrentPublishedVersionId { get; }

    public long Version { get; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset UpdatedAt { get; }

    public bool IsArchived => Status == TemplateStatus.Archived;

    /// <summary>A new template: draft state, version 1 (API §7), with a canonical name (validated by the policy first).</summary>
    public static Template Create(Guid id, Guid workspaceId, string canonicalName, DateTimeOffset now)
    {
        RequireIds(id, workspaceId);
        RequireCanonicalName(canonicalName);
        return new Template(id, workspaceId, canonicalName, TemplateStatus.Draft, null, 1, now, now);
    }

    public static Template FromPersisted(
        Guid id, Guid workspaceId, string name, string status, Guid? currentPublishedVersionId, long version, DateTimeOffset createdAt,
        DateTimeOffset updatedAt)
    {
        RequireIds(id, workspaceId);
        if (!TemplateStatus.IsKnown(status) || version < 1)
        {
            throw new InvalidOperationException("A stored template row is outside its CHECK constraints.");
        }

        return new Template(id, workspaceId, name, status, currentPublishedVersionId, version, createdAt, updatedAt);
    }

    /// <summary>The next representation after a metadata change (rename and/or description): version + 1.</summary>
    public Template WithMetadataChange(string canonicalName, DateTimeOffset now)
    {
        RequireCanonicalName(canonicalName);
        return new Template(Id, WorkspaceId, canonicalName, Status, CurrentPublishedVersionId, checked(Version + 1), CreatedAt, now);
    }

    /// <summary>A field replacement touches the template's <c>updated_at</c> only; its version and tag stay (design §8).</summary>
    public Template Touched(DateTimeOffset now) =>
        new(Id, WorkspaceId, Name, Status, CurrentPublishedVersionId, Version, CreatedAt, now);

    /// <summary>
    /// T03 publish (design T03 §6, I-2, I-3): the template becomes <c>published</c> and points at the promoted version; its
    /// representation changes, so <c>version + 1</c>. Never from <c>archived</c>.
    /// </summary>
    public Template Published(Guid versionId, DateTimeOffset now)
    {
        if (versionId == Guid.Empty)
        {
            throw new ArgumentException("The published version id must not be empty.", nameof(versionId));
        }

        if (IsArchived)
        {
            throw new InvalidOperationException("An archived template cannot be published.");
        }

        return new Template(Id, WorkspaceId, Name, TemplateStatus.Published, versionId, checked(Version + 1), CreatedAt, now);
    }

    /// <summary>T03 archive (I-4): terminal; the pointer is kept; <c>version + 1</c>.</summary>
    public Template Archived(DateTimeOffset now)
    {
        if (IsArchived)
        {
            throw new InvalidOperationException("The template is already archived.");
        }

        return new Template(Id, WorkspaceId, Name, TemplateStatus.Archived, CurrentPublishedVersionId, checked(Version + 1), CreatedAt, now);
    }

    public override string ToString() => $"{nameof(Template)} {{ {Id} }}";

    private static void RequireIds(Guid id, Guid workspaceId)
    {
        if (id == Guid.Empty || workspaceId == Guid.Empty)
        {
            throw new ArgumentException("Template ids must not be empty.");
        }
    }

    private static void RequireCanonicalName(string name)
    {
        if (TemplateMetadataPolicy.CheckName(name, out var canonical) != RequirementFields.FieldViolation.None
            || !string.Equals(canonical, name, StringComparison.Ordinal))
        {
            throw new ArgumentException("The template name was not validated and canonicalized.", nameof(name));
        }
    }
}

/// <summary>
/// One revision of a template (design §6.1): the single open draft or an immutable published version. Its representation
/// version changes only when its field list changes (a replace); the description is not part of <c>TemplateVersionView</c>.
/// </summary>
public sealed record TemplateRevision(
    Guid Id, Guid WorkspaceId, Guid TemplateId, int Revision, string Status, DateTimeOffset? PublishedAt, long Version,
    string? Description, DateTimeOffset CreatedAt)
{
    public bool IsDraft => Status == TemplateStatus.Draft;

    public bool IsPublished => Status == TemplateStatus.Published;

    /// <summary>
    /// T03 publish (I-2): the open draft is promoted in place; its representation (<c>published</c>) changes, so
    /// <c>version + 1</c> (VBM rule 1). The name snapshot is stored with the row by the store.
    /// </summary>
    public TemplateRevision Promoted(DateTimeOffset now)
    {
        if (!IsDraft)
        {
            throw new InvalidOperationException("Only the open draft can be published.");
        }

        return this with { Status = TemplateStatus.Published, PublishedAt = now, Version = checked(Version + 1) };
    }

    public override string ToString() => $"{nameof(TemplateRevision)} {{ {Id} }}";
}
