using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Templates.Application.Templates;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Domain.Templates;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DocRelay.Templates.Infrastructure.Persistence;

/// <summary>
/// <see cref="ITemplateStore"/> on <see cref="TemplatesDbContext"/> (<c>docrelay_app</c>; RLS <c>tenant_scope</c>, the restrictive
/// draft-only policies and the EF tenant filter). Raw SQL, each a reviewed inventory row:
/// <list type="bullet">
/// <item>RS-40 <see cref="LockTemplateAsync"/>: the template row <c>FOR NO KEY UPDATE</c> (design §8, RR-1).</item>
/// <item>RS-41 <see cref="LockDraftAsync"/>: the open draft <c>FOR UPDATE</c>; never a published row (RR-4).</item>
/// <item>RS-42 <see cref="NowAsync"/>: <c>clock_timestamp()</c>.</item>
/// <item>RS-43 <see cref="MeasureAsync"/>: the size statement (VBM rule 3): counter and emitted size S, no field data.</item>
/// <item>RS-44 <see cref="LoadIfCounterAsync"/>: the conditioned load (VBM rule 2): one non-locking statement, the version
/// row with its fields as an outer join, only if the counter matches.</item>
/// <item>RS-45 <see cref="ListPublishedMeasuresAsync"/>: a page of published versions' measures.</item>
/// <item>RS-46 <see cref="LoadSourceIfCounterAsync"/> (T03): duplicate's conditioned load, as RS-44 plus the name of the same
/// snapshot through an INNER join to the template.</item>
/// </list>
/// S = Σ over the version's fields of <c>octet_length(config::text)</c> + the octet lengths of <c>field_key</c>, <c>label</c>,
/// <c>help_text</c> and <c>type</c> + 64 per field (design §22.14). Only the open-draft 23505 maps to a result; every other
/// database error propagates (500 with rollback).
/// </summary>
internal sealed class TemplateStore(TemplatesDbContext db, IWorkspaceScope scope) : ITemplateStore
{
    private const string UniqueViolation = "23505";
    private const int PerFieldOverhead = 64;

    private Guid WorkspaceId => scope.WorkspaceId ?? throw new InvalidOperationException("Templates are read and written only in an entered scope.");

    public Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(ct =>
            db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct), cancellationToken);

    public async Task<Template?> LockTemplateAsync(Guid templateId, CancellationToken cancellationToken)
    {
        var workspaceId = WorkspaceId;
        var rows = await db.ExecuteInTenantTransactionAsync(ct => db.Database.SqlQuery<LockedTemplate>($"""
                SELECT id AS "Id", workspace_id AS "WorkspaceId", name AS "Name", status AS "Status",
                       current_published_version_id AS "CurrentPublishedVersionId", version AS "Version", created_at AS "CreatedAt",
                       updated_at AS "UpdatedAt"
                FROM templates.templates WHERE workspace_id = {workspaceId} AND id = {templateId} FOR NO KEY UPDATE
                """).ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        return rows is [var r]
            ? Template.FromPersisted(r.Id, r.WorkspaceId, r.Name, r.Status, r.CurrentPublishedVersionId, r.Version, r.CreatedAt, r.UpdatedAt)
            : null;
    }

    public async Task<TemplateRevision?> LockDraftAsync(Guid templateId, CancellationToken cancellationToken)
    {
        var workspaceId = WorkspaceId;
        var rows = await db.ExecuteInTenantTransactionAsync(ct => db.Database.SqlQuery<LockedVersion>($"""
                SELECT id AS "Id", workspace_id AS "WorkspaceId", template_id AS "TemplateId", revision AS "Revision", status AS "Status",
                       published_at AS "PublishedAt", version AS "Version", description AS "Description", created_at AS "CreatedAt"
                FROM templates.template_versions
                WHERE workspace_id = {workspaceId} AND template_id = {templateId} AND status = 'draft' FOR UPDATE
                """).ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        return rows is [var r] ? r.ToRevision() : null;
    }

    public async Task<TemplateRevision?> FindDraftAsync(Guid templateId, CancellationToken cancellationToken)
    {
        var row = await db.ExecuteInTenantTransactionAsync(ct => db.Versions.AsNoTracking()
            .Where(v => v.TemplateId == templateId && v.Status == TemplateStatus.Draft)
            .SingleOrDefaultAsync(ct), cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToRevision(row);
    }

    public Task<int> MaxRevisionAsync(Guid templateId, CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(ct => db.Versions.Where(v => v.TemplateId == templateId)
            .MaxAsync(static v => (int?)v.Revision, ct), cancellationToken)
            .ContinueWith(static t => t.Result ?? 0, cancellationToken, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    public Task InsertTemplateAsync(Template template, TemplateRevision draft, IReadOnlyList<NewTemplateField> fields, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(fields);
        return InsertTemplateCoreAsync(template, draft, fields, cancellationToken);
    }

    /// <summary>
    /// One flush per table, parent first: the foreign keys exist only in the frozen SQL (not in the EF model), so EF does not
    /// order the inserts; each helper call joins the operation's tenant transaction and flushes its rows.
    /// </summary>
    private async Task InsertTemplateCoreAsync(Template template, TemplateRevision draft, IReadOnlyList<NewTemplateField> fields, CancellationToken cancellationToken)
    {
        await db.ExecuteInTenantTransactionAsync(_ =>
        {
            db.Templates.Add(new TemplateRow
            {
                Id = template.Id, WorkspaceId = template.WorkspaceId, Name = template.Name, Status = template.Status,
                CurrentPublishedVersionId = null, Version = template.Version, CreatedAt = template.CreatedAt, UpdatedAt = template.UpdatedAt,
            });
            return Task.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);
        await InsertVersionAndFieldsAsync(draft, fields, cancellationToken).ConfigureAwait(false);
    }

    private async Task InsertVersionAndFieldsAsync(TemplateRevision draft, IReadOnlyList<NewTemplateField> fields, CancellationToken cancellationToken)
    {
        await db.ExecuteInTenantTransactionAsync(_ =>
        {
            db.Versions.Add(VersionRow(draft));
            return Task.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);
        if (fields.Count > 0)
        {
            await db.ExecuteInTenantTransactionAsync(_ =>
            {
                db.Fields.AddRange(fields.Select(f => FieldRow(draft, f)));
                return Task.CompletedTask;
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<DraftInsertResult> InsertDraftAsync(TemplateRevision draft, IReadOnlyList<NewTemplateField> fields, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(fields);
        try
        {
            await InsertVersionAndFieldsAsync(draft, fields, cancellationToken).ConfigureAwait(false);
            return DraftInsertResult.Inserted;
        }
        catch (Exception error) when (IsOpenDraftDuplicate(error))
        {
            db.ChangeTracker.Clear(); // the failed statement aborted the joined transaction; the pipeline rolls it back
            return DraftInsertResult.OpenDraftExists;
        }
    }

    public async Task<bool> ReplaceFieldsAsync(TemplateRevision draft, IReadOnlyList<NewTemplateField> fields, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(fields);
        var stamped = draft with { CreatedAt = now };
        await db.ExecuteInTenantTransactionAsync(ct => db.Fields.Where(f => f.TemplateVersionId == draft.Id).ExecuteDeleteAsync(ct), cancellationToken)
            .ConfigureAwait(false);
        await db.ExecuteInTenantTransactionAsync(_ =>
        {
            db.Fields.AddRange(fields.Select(f => FieldRow(stamped, f)));
            return Task.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);
        var bumped = await db.ExecuteInTenantTransactionAsync(ct => db.Versions
            .Where(v => v.Id == draft.Id && v.Version == draft.Version && v.Status == TemplateStatus.Draft)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.Version, draft.Version + 1), ct), cancellationToken).ConfigureAwait(false);
        return bumped == 1;
    }

    public async Task<bool> UpdateTemplateAsync(Template current, Template next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(next);
        var updated = await db.ExecuteInTenantTransactionAsync(ct => db.Templates
            .Where(t => t.Id == current.Id && t.Version == current.Version)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Name, next.Name)
                .SetProperty(t => t.Version, next.Version)
                .SetProperty(t => t.UpdatedAt, next.UpdatedAt), ct), cancellationToken).ConfigureAwait(false);
        return updated == 1;
    }

    public Task TouchTemplateAsync(Guid templateId, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(ct => db.Templates.Where(t => t.Id == templateId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.UpdatedAt, now), ct), cancellationToken);

    public Task UpdateDraftDescriptionAsync(Guid draftId, string? description, CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(ct => db.Versions.Where(v => v.Id == draftId && v.Status == TemplateStatus.Draft)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.Description, description), ct), cancellationToken);

    public async Task<TemplateDetails?> FindTemplateAsync(Guid templateId, CancellationToken cancellationToken)
    {
        var rows = await db.ExecuteInTenantTransactionAsync(ct => Views(db.Templates.AsNoTracking().Where(t => t.Id == templateId))
            .ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        return rows is [var row] ? row.ToDetails() : null;
    }

    public async Task<IReadOnlyList<TemplateDetails>> ListTemplatesAsync(TemplateListFilter filter, KeysetPosition? after, int take, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var statuses = filter.Statuses.ToList();
        var query = db.Templates.AsNoTracking().Where(t => statuses.Contains(t.Status));
        if (filter.FoldedSearch is { } term)
        {
            // ASCII case-folded substring (strpos): lower() under the C collation folds ASCII letters only, as the folded term.
            // Translated to SQL (lower(name COLLATE "C") ... strpos), never evaluated in .NET: the culture analyzers do not apply,
            // and Npgsql translates ToLower(), not ToLowerInvariant().
#pragma warning disable CA1862, CA1304, CA1311
            query = query.Where(t => EF.Functions.Collate(t.Name, "C").ToLower().Contains(term));
#pragma warning restore CA1862, CA1304, CA1311
        }

        if (after is { } position)
        {
            var (timestamp, id) = (position.Timestamp, position.Id);
            query = query.Where(t => t.UpdatedAt < timestamp || (t.UpdatedAt == timestamp && t.Id.CompareTo(id) < 0));
        }

        var rows = await db.ExecuteInTenantTransactionAsync(ct => Views(query
            .OrderByDescending(static t => t.UpdatedAt).ThenByDescending(static t => t.Id)
            .Take(take)).ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        return rows.ConvertAll(static r => r.ToDetails());
    }

    public async Task<VersionMeasure?> MeasureAsync(Guid templateId, VersionPurpose purpose, Guid? versionId, CancellationToken cancellationToken)
    {
        var workspaceId = WorkspaceId;
        var id = versionId ?? Guid.Empty;
        var kind = Kind(purpose);
        var rows = await BoundedAsync(() => db.ExecuteInTenantTransactionAsync(ct => db.Database.SqlQuery<MeasureRow>($"""
                SELECT v.id AS "VersionId", v.template_id AS "TemplateId", v.revision AS "Revision", (v.status = 'draft') AS "IsDraft",
                       v.version AS "Counter", v.published_at AS "PublishedAt",
                       COALESCE((SELECT sum(octet_length(f.config::text) + octet_length(f.field_key) + octet_length(f.label)
                                            + COALESCE(octet_length(f.help_text), 0) + octet_length(f.type) + {PerFieldOverhead})
                                 FROM templates.template_fields f
                                 WHERE f.workspace_id = v.workspace_id AND f.template_version_id = v.id), 0)::bigint AS "Size"
                FROM templates.template_versions v
                WHERE v.workspace_id = {workspaceId} AND v.template_id = {templateId}
                  AND CASE {kind}
                        WHEN 0 THEN v.status = 'draft'
                        WHEN 1 THEN v.id = {id}
                        WHEN 2 THEN v.id = {id} AND v.status = 'published'
                        WHEN 3 THEN v.status = 'published' AND v.id = COALESCE(NULLIF({id}, '00000000-0000-0000-0000-000000000000'::uuid),
                             (SELECT t.current_published_version_id FROM templates.templates t WHERE t.workspace_id = {workspaceId} AND t.id = {templateId}))
                        ELSE v.id = COALESCE(
                             (SELECT d.id FROM templates.template_versions d
                              WHERE d.workspace_id = {workspaceId} AND d.template_id = {templateId} AND d.status = 'draft'),
                             (SELECT t.current_published_version_id FROM templates.templates t WHERE t.workspace_id = {workspaceId} AND t.id = {templateId}))
                      END
                """).ToListAsync(ct), cancellationToken)).ConfigureAwait(false);
        return rows is [var r] ? r.ToMeasure() : null;
    }

    public async Task<LoadedTemplateVersion?> LoadIfCounterAsync(Guid templateId, Guid versionId, long counter, bool publishedOnly, CancellationToken cancellationToken)
    {
        var workspaceId = WorkspaceId;
        var rows = await BoundedAsync(() => db.ExecuteInTenantTransactionAsync(ct => db.Database.SqlQuery<LoadRow>($"""
                SELECT v.id AS "Id", v.workspace_id AS "WorkspaceId", v.template_id AS "TemplateId", v.revision AS "Revision",
                       v.status AS "Status", v.published_at AS "PublishedAt", v.version AS "Version",
                       CASE WHEN row_number() OVER (ORDER BY f.position) = 1 THEN v.description END AS "Description",
                       v.created_at AS "CreatedAt", v.configuration_version AS "ConfigurationVersion",
                       f.field_key AS "FieldKey", f.label AS "Label", f.help_text AS "HelpText", f.is_required AS "IsRequired",
                       f.position AS "Position", f.type AS "Type", f.config::text AS "Config"
                FROM templates.template_versions v
                LEFT JOIN templates.template_fields f ON f.workspace_id = v.workspace_id AND f.template_version_id = v.id
                WHERE v.workspace_id = {workspaceId} AND v.template_id = {templateId} AND v.id = {versionId} AND v.version = {counter}
                  AND (NOT {publishedOnly} OR v.status = 'published')
                ORDER BY f.position
                """).ToListAsync(ct), cancellationToken)).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null; // changed or not visible: nothing materialized
        }

        var first = rows[0];
        var revision = new TemplateRevision(first.Id, first.WorkspaceId, first.TemplateId, first.Revision, first.Status, first.PublishedAt,
            first.Version, first.Description, first.CreatedAt);
        var fields = rows.Where(static r => r.FieldKey is not null)
            .Select(r => new StoredRequirementFieldColumns(r.FieldKey!, r.Label!, r.HelpText, r.IsRequired!.Value, r.Position!.Value, r.Type!,
                r.ConfigurationVersion, r.Config!))
            .ToList();
        return new LoadedTemplateVersion(revision, fields);
    }

    public async Task<IReadOnlyList<VersionMeasure>> ListPublishedMeasuresAsync(Guid templateId, KeysetPosition? after, int take, CancellationToken cancellationToken)
    {
        var workspaceId = WorkspaceId;
        var hasAfter = after is not null;
        var afterAt = after?.Timestamp ?? DateTimeOffset.UnixEpoch;
        var afterId = after?.Id ?? Guid.Empty;
        var rows = await BoundedAsync(() => db.ExecuteInTenantTransactionAsync(ct => db.Database.SqlQuery<MeasureRow>($"""
                SELECT v.id AS "VersionId", v.template_id AS "TemplateId", v.revision AS "Revision", false AS "IsDraft",
                       v.version AS "Counter", v.published_at AS "PublishedAt",
                       COALESCE((SELECT sum(octet_length(f.config::text) + octet_length(f.field_key) + octet_length(f.label)
                                            + COALESCE(octet_length(f.help_text), 0) + octet_length(f.type) + {PerFieldOverhead})
                                 FROM templates.template_fields f
                                 WHERE f.workspace_id = v.workspace_id AND f.template_version_id = v.id), 0)::bigint AS "Size"
                FROM templates.template_versions v
                WHERE v.workspace_id = {workspaceId} AND v.template_id = {templateId} AND v.status = 'published'
                  AND (NOT {hasAfter} OR (v.published_at, v.id) < ({afterAt}, {afterId}))
                ORDER BY v.published_at DESC, v.id DESC
                LIMIT {take}
                """).ToListAsync(ct), cancellationToken)).ConfigureAwait(false);
        return rows.ConvertAll(static r => r.ToMeasure());
    }

    public Task<bool> HasRequiredFieldAsync(Guid versionId, CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(ct => db.Fields.AnyAsync(f => f.TemplateVersionId == versionId && f.IsRequired, ct), cancellationToken);

    public async Task<bool> PromoteDraftAsync(TemplateRevision draft, TemplateRevision promoted, string nameSnapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(promoted);
        var updated = await db.ExecuteInTenantTransactionAsync(ct => db.Versions
            .Where(v => v.Id == draft.Id && v.Version == draft.Version && v.Status == TemplateStatus.Draft)
            .ExecuteUpdateAsync(u => u
                .SetProperty(v => v.Status, promoted.Status)
                .SetProperty(v => v.PublishedAt, promoted.PublishedAt)
                .SetProperty(v => v.Name, nameSnapshot)
                .SetProperty(v => v.Version, promoted.Version), ct), cancellationToken).ConfigureAwait(false);
        return updated == 1;
    }

    public async Task<bool> UpdateTemplateStateAsync(Template current, Template next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(next);
        var updated = await db.ExecuteInTenantTransactionAsync(ct => db.Templates
            .Where(t => t.Id == current.Id && t.Version == current.Version)
            .ExecuteUpdateAsync(u => u
                .SetProperty(t => t.Status, next.Status)
                .SetProperty(t => t.CurrentPublishedVersionId, next.CurrentPublishedVersionId)
                .SetProperty(t => t.Version, next.Version)
                .SetProperty(t => t.UpdatedAt, next.UpdatedAt), ct), cancellationToken).ConfigureAwait(false);
        return updated == 1;
    }

    public async Task<LoadedTemplateSource?> LoadSourceIfCounterAsync(Guid templateId, Guid versionId, long counter, CancellationToken cancellationToken)
    {
        var workspaceId = WorkspaceId;
        var rows = await BoundedAsync(() => db.ExecuteInTenantTransactionAsync(ct => db.Database.SqlQuery<SourceRow>($"""
                SELECT v.id AS "Id", v.workspace_id AS "WorkspaceId", v.template_id AS "TemplateId", v.revision AS "Revision",
                       v.status AS "Status", v.published_at AS "PublishedAt", v.version AS "Version",
                       CASE WHEN row_number() OVER (ORDER BY f.position) = 1 THEN v.description END AS "Description",
                       CASE WHEN row_number() OVER (ORDER BY f.position) = 1
                            THEN CASE WHEN v.status = 'published' THEN v.name ELSE t.name END END AS "SourceName",
                       v.created_at AS "CreatedAt", v.configuration_version AS "ConfigurationVersion",
                       f.field_key AS "FieldKey", f.label AS "Label", f.help_text AS "HelpText", f.is_required AS "IsRequired",
                       f.position AS "Position", f.type AS "Type", f.config::text AS "Config"
                FROM templates.template_versions v
                JOIN templates.templates t ON t.workspace_id = v.workspace_id AND t.id = v.template_id
                LEFT JOIN templates.template_fields f ON f.workspace_id = v.workspace_id AND f.template_version_id = v.id
                WHERE v.workspace_id = {workspaceId} AND v.template_id = {templateId} AND v.id = {versionId} AND v.version = {counter}
                ORDER BY f.position
                """).ToListAsync(ct), cancellationToken)).ConfigureAwait(false);
        if (rows.Count == 0 || rows[0].SourceName is not { } name)
        {
            return null; // changed or not visible: nothing materialized
        }

        var first = rows[0];
        var revision = new TemplateRevision(first.Id, first.WorkspaceId, first.TemplateId, first.Revision, first.Status, first.PublishedAt,
            first.Version, first.Description, first.CreatedAt);
        var fields = rows.Where(static r => r.FieldKey is not null)
            .Select(r => new StoredRequirementFieldColumns(r.FieldKey!, r.Label!, r.HelpText, r.IsRequired!.Value, r.Position!.Value, r.Type!,
                r.ConfigurationVersion, r.Config!))
            .ToList();
        return new LoadedTemplateSource(new LoadedTemplateVersion(revision, fields), name);
    }

    /// <summary>The size statement's predicate for a purpose (RS-43); <see cref="VersionPurpose.PublishDraft"/> measures the open draft.</summary>
    private static int Kind(VersionPurpose purpose) => purpose switch
    {
        VersionPurpose.Draft or VersionPurpose.PublishDraft => 0,
        VersionPurpose.ById => 1,
        VersionPurpose.PublishedItem => 2,
        VersionPurpose.LatestPublished => 3,
        VersionPurpose.LatestRevision => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(purpose)),
    };

    private IQueryable<ViewRow> Views(IQueryable<TemplateRow> templates) =>
        templates.Select(t => new ViewRow
        {
            Id = t.Id,
            Name = t.Name,
            Status = t.Status,
            LatestPublishedVersionId = t.CurrentPublishedVersionId,
            Version = t.Version,
            UpdatedAt = t.UpdatedAt,
            HasDraft = db.Versions.Any(v => v.TemplateId == t.Id && v.Status == TemplateStatus.Draft),
            DraftDescription = db.Versions.Where(v => v.TemplateId == t.Id && v.Status == TemplateStatus.Draft).Select(static v => v.Description).FirstOrDefault(),
            PublishedDescription = db.Versions.Where(v => v.Id == t.CurrentPublishedVersionId).Select(static v => v.Description).FirstOrDefault(),
        });

    private static TemplateVersionRow VersionRow(TemplateRevision r) => new()
    {
        Id = r.Id, WorkspaceId = r.WorkspaceId, TemplateId = r.TemplateId, Revision = r.Revision, Status = r.Status, PublishedAt = r.PublishedAt,
        ConfigurationVersion = 1, Version = r.Version, Description = r.Description, CreatedAt = r.CreatedAt,
    };

    private static TemplateFieldRow FieldRow(TemplateRevision version, NewTemplateField f) => new()
    {
        Id = Guid.CreateVersion7(), WorkspaceId = version.WorkspaceId, TemplateVersionId = version.Id, FieldKey = f.FieldKey, Label = f.Label,
        HelpText = f.HelpText, Type = f.TypeWireValue, IsRequired = f.IsRequired, Position = f.Position, Config = f.CanonicalConfigJson,
        CreatedAt = version.CreatedAt,
    };

    private static TemplateRevision ToRevision(TemplateVersionRow r) =>
        new(r.Id, r.WorkspaceId, r.TemplateId, r.Revision, r.Status, r.PublishedAt, r.Version, r.Description, r.CreatedAt);

    /// <summary>
    /// The size statements and the conditioned load run under the runtime role's pinned <c>statement_timeout</c>; its expiry
    /// (SQLSTATE 57014) is a port-level <see cref="TemplateStatementTimeoutException"/>, mapped to 503 by the callers
    /// (design §10.10, §21.5 D), never an unhandled error.
    /// </summary>
    private static async Task<T> BoundedAsync<T>(Func<Task<T>> statement)
    {
        try
        {
            return await statement().ConfigureAwait(false);
        }
        catch (Exception error) when (IsStatementTimeout(error))
        {
            throw new TemplateStatementTimeoutException("A Templates read statement exceeded its timeout.", error);
        }
    }

    /// <summary>
    /// A server-side statement timeout (57014) only. Npgsql reports a cancellation it requested (the request was aborted) as
    /// an <see cref="OperationCanceledException"/> carrying the same 57014; that is a gone client, not a timeout, and ends
    /// quietly (security review N-1).
    /// </summary>
    internal static bool IsStatementTimeout(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException)
            {
                return false;
            }

            if (current is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled })
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsOpenDraftDuplicate(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: UniqueViolation } postgres)
            {
                return postgres.ConstraintName == TemplatesDbContext.OpenDraftUnique;
            }
        }

        return false;
    }

    private sealed record LockedTemplate(
        Guid Id, Guid WorkspaceId, string Name, string Status, Guid? CurrentPublishedVersionId, long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
    {
        public override string ToString() => $"{nameof(LockedTemplate)} {{ {Id} }}";
    }

    private sealed record LockedVersion(
        Guid Id, Guid WorkspaceId, Guid TemplateId, int Revision, string Status, DateTimeOffset? PublishedAt, long Version, string? Description, DateTimeOffset CreatedAt)
    {
        public TemplateRevision ToRevision() => new(Id, WorkspaceId, TemplateId, Revision, Status, PublishedAt, Version, Description, CreatedAt);

        public override string ToString() => $"{nameof(LockedVersion)} {{ {Id} }}";
    }

    private sealed record MeasureRow(Guid VersionId, Guid TemplateId, int Revision, bool IsDraft, long Counter, DateTimeOffset? PublishedAt, long Size)
    {
        public VersionMeasure ToMeasure() => new(VersionId, TemplateId, Revision, IsDraft, Counter, Size, PublishedAt);

        public override string ToString() => $"{nameof(MeasureRow)} {{ {VersionId} }}";
    }

    private sealed record LoadRow(
        Guid Id, Guid WorkspaceId, Guid TemplateId, int Revision, string Status, DateTimeOffset? PublishedAt, long Version, string? Description,
        DateTimeOffset CreatedAt, short ConfigurationVersion, string? FieldKey, string? Label, string? HelpText, bool? IsRequired, int? Position,
        string? Type, string? Config)
    {
        public override string ToString() => $"{nameof(LoadRow)} {{ {Id} }}";
    }

    private sealed record SourceRow(
        Guid Id, Guid WorkspaceId, Guid TemplateId, int Revision, string Status, DateTimeOffset? PublishedAt, long Version, string? Description,
        string? SourceName, DateTimeOffset CreatedAt, short ConfigurationVersion, string? FieldKey, string? Label, string? HelpText, bool? IsRequired,
        int? Position, string? Type, string? Config)
    {
        public override string ToString() => $"{nameof(SourceRow)} {{ {Id} }}";
    }

    private sealed class ViewRow
    {
        public Guid Id { get; init; }

        public string Name { get; init; } = "";

        public string Status { get; init; } = "";

        public Guid? LatestPublishedVersionId { get; init; }

        public long Version { get; init; }

        public DateTimeOffset UpdatedAt { get; init; }

        public bool HasDraft { get; init; }

        public string? DraftDescription { get; init; }

        public string? PublishedDescription { get; init; }

        /// <summary>
        /// Design §6.7: the open draft's description wins (a cleared one is omitted, never falling back). Deliberately shown to
        /// every reader of the template view, Viewers included: §6.7 decides it for the template-level description, and it is
        /// not an exception to OD-T02-8, which governs draft field reads (security review N-3).
        /// </summary>
        public TemplateDetails ToDetails() =>
            new(Id, Name, HasDraft ? DraftDescription : PublishedDescription, Status, LatestPublishedVersionId, Version, UpdatedAt);
    }
}
