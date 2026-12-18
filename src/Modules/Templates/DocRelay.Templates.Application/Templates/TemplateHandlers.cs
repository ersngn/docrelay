using DocRelay.Audit.Contracts;
using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Domain.RequirementFields;
using DocRelay.Templates.Domain.Templates;
using DocRelay.Workspaces.Contracts;

namespace DocRelay.Templates.Application.Templates;

/// <summary>
/// The shared parts of the T02 writes (design §8, §8.1): the in-transaction membership guard (RS-37, first), the audit intent
/// (ids only, OD-T02-9), and the mapping of codec and list-rule outcomes to problems. The pipeline has already authorized,
/// validated (400s), opened the tenant unit of work and, for the creates, reserved the idempotency key.
/// </summary>
public sealed class TemplateWriter(IWorkspaceMembershipGuard guard, ITemplateStore store, IOutbox outbox, ICurrentActor actor, IWorkspaceScope scope)
{
    public const string CreatedAction = "template.created";
    public const string MetadataUpdatedAction = "template.metadata_updated";
    public const string DraftCreatedAction = "template.draft_created";
    public const string FieldsReplacedAction = "template.fields_replaced";
    public const string PublishedAction = "template.published";
    public const string ArchivedAction = "template.archived";
    public const string DuplicatedAction = "template.duplicated";

    /// <summary>At most ten problems per response across envelope members and fields (O-T02-3, CAP-1).</summary>
    public const int MaxProblems = 10;

    public ITemplateStore Store => store;

    public Guid WorkspaceId => scope.WorkspaceId ?? throw new InvalidOperationException("Templates run only in an entered workspace scope.");

    public async Task<Error?> GuardAsync(CancellationToken cancellationToken) =>
        await guard.RevalidateWriteAsync(cancellationToken).ConfigureAwait(false) switch
        {
            MembershipGuardResult.Allowed => null,
            MembershipGuardResult.Forbidden => Error.Forbidden,
            _ => Error.NotFound,
        };

    public async Task AuditAsync(string action, string resourceType, Guid resourceId, long version, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var userId = Guid.TryParse(actor.SubjectId, out var id) && id != Guid.Empty
            ? id
            : throw new InvalidOperationException("Template mutations are made by business users only.");
        await outbox.EnqueueAsync(
            new AuditRequested(action, WorkspaceId, userId, resourceType, resourceId, at),
            new IntegrationEventMetadata(resourceId, version, Guid.CreateVersion7()),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The handler's classification of a codec outcome (T01 §5.3 step 4; design §6.6): an InvalidRequest problem is 400 (a
    /// missing validator); relation problems are 422; then the list rules, which run only on a successful outcome.
    /// </summary>
    public static Error? Classify(RequirementFieldListOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (!outcome.Succeeded)
        {
            var invalid = outcome.Problems.Any(static p => p.Class == RequirementFieldProblemClass.InvalidRequest);
            var errors = outcome.Problems.Take(MaxProblems).Select(static p => new FieldError(p.Path, p.Code)).ToList();
            return invalid ? Error.Validation(errors) : new Error(ErrorCodes.DomainValidationFailed, errors);
        }

        var list = TemplateFieldListRules.Check(outcome.Fields.Select(static f => new FieldIdentity(f.Field.FieldKey, f.Field.Position)).ToList());
        return list.Count == 0
            ? null
            : new Error(ErrorCodes.DomainValidationFailed, list.Take(MaxProblems).Select(static p =>
                new FieldError($"fields[{p.Index}].{(p.Member == FieldListMember.FieldKey ? "fieldKey" : "position")}", FieldErrorCodes.Invalid)).ToList());
    }

    /// <summary>The canonical rows of a successful outcome (O-ALL-1: only canonical strings are persisted).</summary>
    public static List<NewTemplateField> Rows(RequirementFieldListOutcome outcome) =>
        outcome.Fields.Select(static f => new NewTemplateField(
            f.Field.FieldKey, f.Field.Label, f.Field.HelpText, f.TypeWireValue, f.Field.IsRequired, f.Field.Position, f.CanonicalConfigJson)).ToList();

    /// <summary>The response's fields: the canonical field strings it wrote, in position order (O-T02-9).</summary>
    public static List<string> Emitted(RequirementFieldListOutcome outcome) =>
        outcome.Fields.OrderBy(static f => f.Field.Position).Select(static f => f.CanonicalFieldJson).ToList();
}

/// <summary>
/// Verify before materialize (VBM, design §21.4.3–§21.4.4). No stored field data is materialized unless the request's
/// reservation already covers R(S) of the exact data the conditioned statement returns: the size statement, a non-waiting
/// growth before the load (own cap → 429, shared capacity → 503), then the conditioned load, at most K attempts. A version
/// larger than S_max is a stored fault (500, before any load). Stored fields are read only through the stored readers; any
/// fault is a 500 without content (O-ALL-2).
/// </summary>
public sealed class TemplateVersionLoader(ITemplateStore store, IRequirementFieldCodec codec, IAdmissionContext admission, TemplateAdmissionOptions options)
{
    private readonly TemplateAdmissionOptions _o = options ?? throw new ArgumentNullException(nameof(options));

    public static Error RateLimited { get; } = new(ErrorCodes.RateLimited);

    public static Error Unavailable { get; } = new(ErrorCodes.ServiceUnavailable);

    public static Error StoredFault { get; } = new(ErrorCodes.InternalError);

    /// <summary>
    /// Loads the version addressed by <paramref name="purpose"/>, starting from <paramref name="verified"/> (a measure the
    /// reservation already covers) or, when null, from a fresh size statement.
    /// </summary>
    public async Task<Result<LoadedTemplateVersion>> LoadAsync(
        Guid templateId, VersionPurpose purpose, Guid? versionId, VersionMeasure? verified, CancellationToken cancellationToken, bool exact = false)
    {
        try
        {
            return await LoadCoreAsync(templateId, purpose, versionId, verified, exact, cancellationToken).ConfigureAwait(false);
        }
        catch (TemplateStatementTimeoutException)
        {
            return Unavailable; // §21.6: statement timeout in the load phase → 503
        }
    }

    private async Task<Result<LoadedTemplateVersion>> LoadCoreAsync(
        Guid templateId, VersionPurpose purpose, Guid? versionId, VersionMeasure? verified, bool exact, CancellationToken cancellationToken)
    {
        var reservation = admission.Current ?? throw new InvalidOperationException("A gated read runs only under an admission reservation.");
        var measure = verified;
        for (var attempt = 0; attempt < _o.LoadAttempts; attempt++)
        {
            measure ??= await store.MeasureAsync(templateId, purpose, versionId, cancellationToken).ConfigureAwait(false);
            if (measure is null)
            {
                return Error.NotFound;
            }

            if (measure.Size > _o.MaxVersionBytes)
            {
                return StoredFault;
            }

            if (Cover(reservation, measure.Size) is { } refused)
            {
                return refused;
            }

            var loaded = await store.LoadIfCounterAsync(templateId, measure.VersionId, measure.Counter,
                publishedOnly: purpose is VersionPurpose.PublishedItem or VersionPurpose.LatestPublished, cancellationToken).ConfigureAwait(false);
            if (loaded is not null)
            {
                return loaded;
            }

            if (exact)
            {
                return Unavailable; // emission pass: changed between the passes (never re-measured)
            }

            versionId ??= measure.VersionId;
            measure = null; // changed or no longer visible: measure again (bounded by K)
        }

        return Unavailable;
    }

    /// <summary>
    /// duplicateTemplate's source (design T03 §7, §14.5): the VBM loop pinned to the selected revision V. The first measure is
    /// the verified pre-dispatch one (or, when the endpoint reserved the minimum, a fresh latest-revision measure); every retry
    /// re-measures V by id, so the copy is exactly one committed state of V with its snapshot's name, never a mix.
    /// </summary>
    public async Task<Result<LoadedTemplateSource>> LoadSourceAsync(Guid templateId, VersionMeasure? verified, CancellationToken cancellationToken)
    {
        try
        {
            var reservation = admission.Current ?? throw new InvalidOperationException("A gated read runs only under an admission reservation.");
            var measure = verified ?? await store.MeasureAsync(templateId, VersionPurpose.LatestRevision, null, cancellationToken).ConfigureAwait(false);
            Guid? pinned = null;
            for (var attempt = 0; attempt < _o.LoadAttempts; attempt++)
            {
                measure ??= await store.MeasureAsync(templateId, VersionPurpose.ById, pinned, cancellationToken).ConfigureAwait(false);
                if (measure is null)
                {
                    return Error.NotFound;
                }

                if (measure.Size > _o.MaxVersionBytes)
                {
                    return StoredFault;
                }

                if (Cover(reservation, measure.Size) is { } refused)
                {
                    return refused;
                }

                var loaded = await store.LoadSourceIfCounterAsync(templateId, measure.VersionId, measure.Counter, cancellationToken).ConfigureAwait(false);
                if (loaded is not null)
                {
                    return loaded;
                }

                pinned = measure.VersionId;
                measure = null;
            }

            return Unavailable;
        }
        catch (TemplateStatementTimeoutException)
        {
            return Unavailable;
        }
    }

    /// <summary>
    /// T03 publish (design T03 §7 step 3): the size statement of a version under the caller's locks and, if R(S) exceeds the
    /// reservation, a non-waiting growth, before anything is written: null when covered; else 404, 500 above S_max, 429/503
    /// for a refused growth, 503 for a statement timeout. Nothing is materialized.
    /// </summary>
    public async Task<Error?> CoverVersionAsync(Guid templateId, Guid versionId, CancellationToken cancellationToken)
    {
        try
        {
            var reservation = admission.Current ?? throw new InvalidOperationException("A gated route runs only under an admission reservation.");
            var measure = await store.MeasureAsync(templateId, VersionPurpose.ById, versionId, cancellationToken).ConfigureAwait(false);
            if (measure is null)
            {
                return Error.NotFound;
            }

            return measure.Size > _o.MaxVersionBytes ? StoredFault : Cover(reservation, measure.Size);
        }
        catch (TemplateStatementTimeoutException)
        {
            return Unavailable;
        }
    }

    /// <summary>VBM rule 4: grow before the load if R(S) exceeds the reservation; never waits.</summary>
    public Error? Cover(IAdmissionReservation reservation, long size)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        var needed = _o.ReadReservation(size);
        if (needed <= reservation.Bytes)
        {
            return null;
        }

        AdmissionOutcome outcome;
        try
        {
            outcome = reservation.TryGrow(needed - reservation.Bytes);
        }
#pragma warning disable CA1031 // I-11: any failure of the gate inside TryGrow is a failed growth (503, fail closed), never a 500
        catch (Exception error) when (error is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return Unavailable; // nothing was charged; the reservation is still released once at the end of the request
        }

        return outcome switch
        {
            AdmissionOutcome.Granted => null,
            AdmissionOutcome.RejectedOwnCap => RateLimited,
            _ => Unavailable,
        };
    }

    /// <summary>Stored-reader output of every field (canonical field JSON), in position order; null on any fault.</summary>
    public IReadOnlyList<string>? ReadFields(LoadedTemplateVersion loaded)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        var fields = new List<string>(loaded.Fields.Count);
        foreach (var row in loaded.Fields.OrderBy(static f => f.Position))
        {
            var outcome = codec.ReadStoredField(row);
            if (outcome.Fault != StoredConfigFault.None || outcome.CanonicalFieldJson is null)
            {
                return null;
            }

            fields.Add(outcome.CanonicalFieldJson);
        }

        return fields;
    }

    /// <summary>The rows a new draft copies from its source: stored-reader output only (O-ALL-1); null on any fault.</summary>
    public IReadOnlyList<NewTemplateField>? CopyRows(LoadedTemplateVersion source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var rows = new List<NewTemplateField>(source.Fields.Count);
        foreach (var row in source.Fields)
        {
            var field = codec.ReadStoredField(row);
            var config = codec.ReadStoredConfig(row.TypeWireValue, row.ConfigVersion, row.ConfigJson);
            if (field.Fault != StoredConfigFault.None || field.Field is not { } f || config.Fault != StoredConfigFault.None || config.CanonicalConfigJson is null)
            {
                return null;
            }

            rows.Add(new NewTemplateField(f.FieldKey, f.Label, f.HelpText, row.TypeWireValue, f.IsRequired, f.Position, config.CanonicalConfigJson));
        }

        return rows;
    }

    public static TemplateVersionDetails Details(TemplateRevision revision, IReadOnlyList<string> fields)
    {
        ArgumentNullException.ThrowIfNull(revision);
        return new TemplateVersionDetails(revision.Id, revision.TemplateId, revision.Revision, revision.IsPublished, revision.Version, fields);
    }
}

/// <summary>
/// CreateTemplate (design §8.1): handler ParseList (before any lock) → membership guard → classification (codec 422 → list
/// 422, rolled back with the reservation) → clock → template (draft, version 1), draft revision 1 with the description,
/// the canonical fields → audit. Receipt: the template id and 201; a replay returns the template's current representation.
/// </summary>
public sealed class CreateTemplateHandler(TemplateWriter writer, IRequirementFieldCodec codec)
    : ICommandHandler<CreateTemplateCommand, TemplateDetails>, IIdempotentHandler<CreateTemplateCommand, TemplateDetails>
{
    public async Task<Result<TemplateDetails>> HandleAsync(CreateTemplateCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var outcome = codec.ParseList(command.FieldsJson, "fields", TemplateWriter.MaxProblems);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        if (TemplateWriter.Classify(outcome) is { } invalid)
        {
            return invalid;
        }

        var (name, description) = TemplateMetadata.Canonical(command.Envelope);
        var now = await writer.Store.NowAsync(cancellationToken).ConfigureAwait(false);
        var template = Template.Create(Guid.CreateVersion7(), writer.WorkspaceId, name!, now);
        var draft = new TemplateRevision(Guid.CreateVersion7(), writer.WorkspaceId, template.Id, 1, TemplateStatus.Draft, null, 1, description, now);
        await writer.Store.InsertTemplateAsync(template, draft, TemplateWriter.Rows(outcome), cancellationToken).ConfigureAwait(false);
        await writer.AuditAsync(TemplateWriter.CreatedAction, TemplateTags.TemplateType, template.Id, template.Version, now, cancellationToken).ConfigureAwait(false);
        return new TemplateDetails(template.Id, template.Name, description, template.Status, null, template.Version, template.UpdatedAt);
    }

    public IdempotencyReceipt CreateReceipt(TemplateDetails result) => new(result?.Id, 201);

    public async Task<Result<TemplateDetails>> ReplayAsync(CreateTemplateCommand command, IdempotencyReceipt receipt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        return receipt.ResourceId is { } id && await writer.Store.FindTemplateAsync(id, cancellationToken).ConfigureAwait(false) is { } current
            ? current
            : Error.NotFound;
    }
}

/// <summary>
/// UpdateTemplateMetadata (design §6.7, §8.1): guard → template lock → 404 → 412 → archived 409 → (description present: no
/// open draft → 409; else draft lock) → no-op 200 (no bump, no audit) → clock → conditional template update → description
/// on the draft → audit. A rename or description change bumps the template version only.
/// </summary>
public sealed class UpdateTemplateMetadataHandler(TemplateWriter writer) : ICommandHandler<UpdateTemplateMetadataCommand, TemplateDetails>
{
    public async Task<Result<TemplateDetails>> HandleAsync(UpdateTemplateMetadataCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        var current = await writer.Store.LockTemplateAsync(command.TemplateId, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return Error.NotFound;
        }

        if (!command.IfMatch.Matches(TemplateTags.ForTemplate(current.Id, current.Version)))
        {
            return Error.VersionMismatch;
        }

        if (current.IsArchived)
        {
            return new Error(ErrorCodes.StateConflict);
        }

        var (name, description) = TemplateMetadata.Canonical(new TemplateEnvelope(command.Name, command.DescriptionPresent, command.Description));
        TemplateRevision? draft = null;
        if (command.DescriptionPresent)
        {
            draft = await writer.Store.LockDraftAsync(command.TemplateId, cancellationToken).ConfigureAwait(false);
            if (draft is null)
            {
                return new Error(ErrorCodes.StateConflict); // no implicit draft creation (§6.7)
            }
        }

        var nameChanges = command.NamePresent && !string.Equals(name, current.Name, StringComparison.Ordinal);
        var descriptionChanges = draft is not null && !string.Equals(description, draft.Description, StringComparison.Ordinal);
        if (!nameChanges && !descriptionChanges)
        {
            return await writer.Store.FindTemplateAsync(current.Id, cancellationToken).ConfigureAwait(false) ?? (Result<TemplateDetails>)Error.NotFound;
        }

        var now = await writer.Store.NowAsync(cancellationToken).ConfigureAwait(false);
        var next = current.WithMetadataChange(nameChanges ? name! : current.Name, now);
        if (!await writer.Store.UpdateTemplateAsync(current, next, cancellationToken).ConfigureAwait(false))
        {
            return Error.VersionMismatch; // unreachable while the row is locked; never overwrites
        }

        if (descriptionChanges)
        {
            await writer.Store.UpdateDraftDescriptionAsync(draft!.Id, description, cancellationToken).ConfigureAwait(false);
        }

        await writer.AuditAsync(TemplateWriter.MetadataUpdatedAction, TemplateTags.TemplateType, next.Id, next.Version, now, cancellationToken).ConfigureAwait(false);
        return await writer.Store.FindTemplateAsync(next.Id, cancellationToken).ConfigureAwait(false) ?? (Result<TemplateDetails>)Error.NotFound;
    }
}

/// <summary>
/// ReplaceTemplateFields (design §8.1): handler ParseList (before the locks) → guard → template <c>FOR NO KEY UPDATE</c> →
/// draft <c>FOR UPDATE</c> → 404 → 412 (draft tag) → archived 409 → codec 422 → list 422 → clock → delete and insert the
/// canonical list → conditional draft <c>version + 1</c> → template <c>updated_at</c> → audit.
/// </summary>
public sealed class ReplaceTemplateFieldsHandler(TemplateWriter writer, IRequirementFieldCodec codec) : ICommandHandler<ReplaceTemplateFieldsCommand, TemplateVersionDetails>
{
    public async Task<Result<TemplateVersionDetails>> HandleAsync(ReplaceTemplateFieldsCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var outcome = codec.ParseList(command.FieldsJson, "fields", TemplateWriter.MaxProblems);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        var template = await writer.Store.LockTemplateAsync(command.TemplateId, cancellationToken).ConfigureAwait(false);
        var draft = template is null ? null : await writer.Store.LockDraftAsync(command.TemplateId, cancellationToken).ConfigureAwait(false);
        if (template is null || draft is null)
        {
            return Error.NotFound;
        }

        if (!command.IfMatch.Matches(TemplateTags.ForVersion(draft.Id, draft.Version)))
        {
            return Error.VersionMismatch;
        }

        if (template.IsArchived)
        {
            return new Error(ErrorCodes.StateConflict);
        }

        if (TemplateWriter.Classify(outcome) is { } invalid)
        {
            return invalid;
        }

        var now = await writer.Store.NowAsync(cancellationToken).ConfigureAwait(false);
        if (!await writer.Store.ReplaceFieldsAsync(draft, TemplateWriter.Rows(outcome), now, cancellationToken).ConfigureAwait(false))
        {
            return Error.VersionMismatch;
        }

        await writer.Store.TouchTemplateAsync(template.Id, now, cancellationToken).ConfigureAwait(false);
        var replaced = draft with { Version = draft.Version + 1 };
        await writer.AuditAsync(TemplateWriter.FieldsReplacedAction, TemplateTags.VersionType, draft.Id, replaced.Version, now, cancellationToken).ConfigureAwait(false);
        return TemplateVersionLoader.Details(replaced, TemplateWriter.Emitted(outcome));
    }
}

/// <summary>
/// CreateTemplateDraft (design §8.1, §21.4.4): guard → template lock → 404 → 412 → archived 409 → open draft 409 → no
/// published version 409 → VBM on the latest published version under the lock (size statement, growth, conditioned plain
/// read) → copy stored-reader output → draft <c>revision = max + 1</c> with the source's description → audit. Replay: guard,
/// then VBM on the receipt's version (draft or published). Receipt: the draft id and 201.
/// </summary>
public sealed class CreateTemplateDraftHandler(TemplateWriter writer, TemplateVersionLoader loader)
    : ICommandHandler<CreateTemplateDraftCommand, TemplateVersionDetails>, IIdempotentHandler<CreateTemplateDraftCommand, TemplateVersionDetails>
{
    public async Task<Result<TemplateVersionDetails>> HandleAsync(CreateTemplateDraftCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        var template = await writer.Store.LockTemplateAsync(command.TemplateId, cancellationToken).ConfigureAwait(false);
        if (template is null)
        {
            return Error.NotFound;
        }

        if (!command.IfMatch.Matches(TemplateTags.ForTemplate(template.Id, template.Version)))
        {
            return Error.VersionMismatch;
        }

        if (template.IsArchived || await writer.Store.FindDraftAsync(template.Id, cancellationToken).ConfigureAwait(false) is not null
            || template.CurrentPublishedVersionId is null)
        {
            return new Error(ErrorCodes.StateConflict);
        }

        var source = await loader.LoadAsync(template.Id, VersionPurpose.LatestPublished, template.CurrentPublishedVersionId, null, cancellationToken)
            .ConfigureAwait(false);
        if (!source.IsSuccess)
        {
            return source.Error;
        }

        var rows = loader.CopyRows(source.Value);
        var emitted = rows is null ? null : loader.ReadFields(source.Value);
        if (rows is null || emitted is null)
        {
            return TemplateVersionLoader.StoredFault;
        }

        var now = await writer.Store.NowAsync(cancellationToken).ConfigureAwait(false);
        var revision = await writer.Store.MaxRevisionAsync(template.Id, cancellationToken).ConfigureAwait(false) + 1;
        var draft = new TemplateRevision(Guid.CreateVersion7(), writer.WorkspaceId, template.Id, revision, TemplateStatus.Draft, null, 1,
            source.Value.Revision.Description, now);
        if (await writer.Store.InsertDraftAsync(draft, rows, cancellationToken).ConfigureAwait(false) == DraftInsertResult.OpenDraftExists)
        {
            return new Error(ErrorCodes.StateConflict);
        }

        await writer.AuditAsync(TemplateWriter.DraftCreatedAction, TemplateTags.VersionType, draft.Id, draft.Version, now, cancellationToken).ConfigureAwait(false);
        return TemplateVersionLoader.Details(draft, emitted);
    }

    public IdempotencyReceipt CreateReceipt(TemplateVersionDetails result) => new(result?.Id, 201);

    public async Task<Result<TemplateVersionDetails>> ReplayAsync(CreateTemplateDraftCommand command, IdempotencyReceipt receipt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(receipt);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        if (receipt.ResourceId is not { } versionId)
        {
            return Error.NotFound;
        }

        var loaded = await loader.LoadAsync(command.TemplateId, VersionPurpose.ById, versionId, null, cancellationToken).ConfigureAwait(false);
        if (!loaded.IsSuccess)
        {
            return loaded.Error;
        }

        return loader.ReadFields(loaded.Value) is { } fields
            ? TemplateVersionLoader.Details(loaded.Value.Revision, fields)
            : TemplateVersionLoader.StoredFault;
    }
}

/// <summary>
/// PublishTemplate (design T03 §7, §14; ADR-022): guard → template <c>FOR NO KEY UPDATE</c> → draft <c>FOR UPDATE</c> → 404 →
/// 412 (template tag, <c>X-Template-If-Match</c>) → 412 (draft tag) → archived 409 → no required field 422 → clock → the
/// conditional promotion of the draft in place with the template's name as its snapshot → the conditional template update
/// (published, pointer, version + 1) → audit → the VBM load of the promoted version through the stored readers. The size
/// statement and any growth run under the draft lock before the promotion (design §7 step 3); a stored fault found while
/// emitting still rolls everything back. Replay: guard, then VBM on the receipt's version (immutable), growing if needed.
/// </summary>
public sealed class PublishTemplateHandler(TemplateWriter writer, TemplateVersionLoader loader)
    : ICommandHandler<PublishTemplateCommand, TemplateVersionDetails>, IIdempotentHandler<PublishTemplateCommand, TemplateVersionDetails>
{
    public static Error NoRequiredField { get; } = new(ErrorCodes.DomainValidationFailed, [new FieldError("fields", FieldErrorCodes.Required)]);

    public async Task<Result<TemplateVersionDetails>> HandleAsync(PublishTemplateCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        var template = await writer.Store.LockTemplateAsync(command.TemplateId, cancellationToken).ConfigureAwait(false);
        var draft = template is null ? null : await writer.Store.LockDraftAsync(command.TemplateId, cancellationToken).ConfigureAwait(false);
        if (template is null || draft is null)
        {
            return Error.NotFound;
        }

        // Both preconditions under both locks (ADR-022 decision 2): nothing can change between the comparison and the promotion.
        if (!command.TemplateIfMatch.Matches(TemplateTags.ForTemplate(template.Id, template.Version))
            || !command.IfMatch.Matches(TemplateTags.ForVersion(draft.Id, draft.Version)))
        {
            return Error.VersionMismatch;
        }

        if (template.IsArchived)
        {
            return new Error(ErrorCodes.StateConflict);
        }

        if (!await writer.Store.HasRequiredFieldAsync(draft.Id, cancellationToken).ConfigureAwait(false))
        {
            return NoRequiredField;
        }

        // Design §7 step 3: measure and grow under the draft lock before anything is written (code review Minor-1).
        if (await loader.CoverVersionAsync(template.Id, draft.Id, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var now = await writer.Store.NowAsync(cancellationToken).ConfigureAwait(false);
        var promoted = draft.Promoted(now);
        var next = template.Published(draft.Id, now);
        if (!await writer.Store.PromoteDraftAsync(draft, promoted, template.Name, cancellationToken).ConfigureAwait(false)
            || !await writer.Store.UpdateTemplateStateAsync(template, next, cancellationToken).ConfigureAwait(false))
        {
            return Error.VersionMismatch; // unreachable under the locks; never overwrites
        }

        await writer.AuditAsync(TemplateWriter.PublishedAction, TemplateTags.VersionType, promoted.Id, promoted.Version, now, cancellationToken).ConfigureAwait(false);
        return await EmitAsync(command.TemplateId, promoted.Id, cancellationToken).ConfigureAwait(false);
    }

    public IdempotencyReceipt CreateReceipt(TemplateVersionDetails result) => new(result?.Id, 200);

    public async Task<Result<TemplateVersionDetails>> ReplayAsync(PublishTemplateCommand command, IdempotencyReceipt receipt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(receipt);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        return receipt.ResourceId is { } versionId
            ? await EmitAsync(command.TemplateId, versionId, cancellationToken).ConfigureAwait(false)
            : Error.NotFound;
    }

    private async Task<Result<TemplateVersionDetails>> EmitAsync(Guid templateId, Guid versionId, CancellationToken cancellationToken)
    {
        var loaded = await loader.LoadAsync(templateId, VersionPurpose.ById, versionId, null, cancellationToken).ConfigureAwait(false);
        if (!loaded.IsSuccess)
        {
            return loaded.Error;
        }

        return loader.ReadFields(loaded.Value) is { } fields
            ? TemplateVersionLoader.Details(loaded.Value.Revision, fields)
            : TemplateVersionLoader.StoredFault;
    }
}

/// <summary>
/// ArchiveTemplate (design T03 §7, I-4): guard → template <c>FOR NO KEY UPDATE</c> → 404 → 412 (template tag) → archived 409 →
/// clock → the conditional update to <c>archived</c> (pointer kept, version + 1) → audit. Versions and fields are untouched.
/// Replay: the current representation.
/// </summary>
public sealed class ArchiveTemplateHandler(TemplateWriter writer)
    : ICommandHandler<ArchiveTemplateCommand, TemplateDetails>, IIdempotentHandler<ArchiveTemplateCommand, TemplateDetails>
{
    public async Task<Result<TemplateDetails>> HandleAsync(ArchiveTemplateCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        var template = await writer.Store.LockTemplateAsync(command.TemplateId, cancellationToken).ConfigureAwait(false);
        if (template is null)
        {
            return Error.NotFound;
        }

        if (!command.IfMatch.Matches(TemplateTags.ForTemplate(template.Id, template.Version)))
        {
            return Error.VersionMismatch;
        }

        if (template.IsArchived)
        {
            return new Error(ErrorCodes.StateConflict);
        }

        var now = await writer.Store.NowAsync(cancellationToken).ConfigureAwait(false);
        var next = template.Archived(now);
        if (!await writer.Store.UpdateTemplateStateAsync(template, next, cancellationToken).ConfigureAwait(false))
        {
            return Error.VersionMismatch; // unreachable under the lock
        }

        await writer.AuditAsync(TemplateWriter.ArchivedAction, TemplateTags.TemplateType, next.Id, next.Version, now, cancellationToken).ConfigureAwait(false);
        return await writer.Store.FindTemplateAsync(next.Id, cancellationToken).ConfigureAwait(false) ?? (Result<TemplateDetails>)Error.NotFound;
    }

    public IdempotencyReceipt CreateReceipt(TemplateDetails result) => new(result?.Id, 200);

    public async Task<Result<TemplateDetails>> ReplayAsync(ArchiveTemplateCommand command, IdempotencyReceipt receipt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        return receipt.ResourceId is { } id && await writer.Store.FindTemplateAsync(id, cancellationToken).ConfigureAwait(false) is { } current
            ? current
            : Error.NotFound;
    }
}

/// <summary>
/// DuplicateTemplate (design T03 §7, §14.5; OD-T03-2 to -4): guard → no lock on the source → the VBM loop pinned to the
/// selected revision V (one conditioned statement: V's fields, description and the name of the same snapshot) → copy the
/// stored-reader output (O-T03-2) → a new draft-only template (name per OD-T03-3) with revision 1 → audit (the new id). The
/// source is never modified or unarchived. Replay: the new template's current representation.
/// </summary>
public sealed class DuplicateTemplateHandler(TemplateWriter writer, TemplateVersionLoader loader)
    : ICommandHandler<DuplicateTemplateCommand, TemplateDetails>, IIdempotentHandler<DuplicateTemplateCommand, TemplateDetails>
{
    public async Task<Result<TemplateDetails>> HandleAsync(DuplicateTemplateCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        var source = await loader.LoadSourceAsync(command.TemplateId, command.Verified, cancellationToken).ConfigureAwait(false);
        if (!source.IsSuccess)
        {
            return source.Error;
        }

        var rows = loader.CopyRows(source.Value.Version);
        if (rows is null)
        {
            return TemplateVersionLoader.StoredFault;
        }

        var description = source.Value.Version.Revision.Description;
        var now = await writer.Store.NowAsync(cancellationToken).ConfigureAwait(false);
        var template = Template.Create(Guid.CreateVersion7(), writer.WorkspaceId, source.Value.Name, now);
        var draft = new TemplateRevision(Guid.CreateVersion7(), writer.WorkspaceId, template.Id, 1, TemplateStatus.Draft, null, 1, description, now);
        await writer.Store.InsertTemplateAsync(template, draft, rows, cancellationToken).ConfigureAwait(false);
        await writer.AuditAsync(TemplateWriter.DuplicatedAction, TemplateTags.TemplateType, template.Id, template.Version, now, cancellationToken).ConfigureAwait(false);
        return new TemplateDetails(template.Id, template.Name, description, template.Status, null, template.Version, template.UpdatedAt);
    }

    public IdempotencyReceipt CreateReceipt(TemplateDetails result) => new(result?.Id, 201);

    public async Task<Result<TemplateDetails>> ReplayAsync(DuplicateTemplateCommand command, IdempotencyReceipt receipt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        return receipt.ResourceId is { } id && await writer.Store.FindTemplateAsync(id, cancellationToken).ConfigureAwait(false) is { } current
            ? current
            : Error.NotFound;
    }
}

/// <summary>GetTemplate: one read in the entered scope.</summary>
public sealed class GetTemplateHandler(ITemplateStore store) : IQueryHandler<GetTemplateQuery, TemplateDetails>
{
    public async Task<Result<TemplateDetails>> HandleAsync(GetTemplateQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return await store.FindTemplateAsync(query.TemplateId, cancellationToken).ConfigureAwait(false) is { } template
            ? template
            : Error.NotFound;
    }
}

/// <summary>ListTemplates: keyset paging over <c>updated_at DESC, id DESC</c>, cursor bound to scope, actor, list, filter and sort.</summary>
public sealed class ListTemplatesHandler(ITemplateStore store, ICursorProtector cursors, IWorkspaceScope scope, ICurrentActor actor)
    : IQueryHandler<ListTemplatesQuery, Page<TemplateDetails>>
{
    public const string ListName = "templates";
    public const string Sort = "updated_at.desc,id.desc";

    public async Task<Result<Page<TemplateDetails>>> HandleAsync(ListTemplatesQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filter = TemplateMetadata.Filter(query.Status, query.Search);
        var binding = CursorBinding.ForCurrent(scope, actor, ListName,
            FilterDigest.Compute([new("status", string.Join(',', filter.Statuses)), new("search", filter.FoldedSearch)]), Sort);
        var start = CursorPaging.Start(cursors, query.Page, binding);
        if (!start.IsSuccess)
        {
            return start.Error;
        }

        var rows = await store.ListTemplatesAsync(filter, start.Value, query.Page.Limit + 1, cancellationToken).ConfigureAwait(false);
        return CursorPaging.ToPage(rows, query.Page.Limit, static t => new KeysetPosition(t.UpdatedAt, t.Id), cursors, binding);
    }
}

/// <summary>The size statement of a gated read, before admission (design §10.3): 404/403, or 500 when above S_max.</summary>
public sealed class MeasureTemplateVersionHandler(ITemplateStore store, TemplateAuthorizer authorizer, TemplateAdmissionOptions options)
    : IQueryHandler<MeasureTemplateVersionQuery, VersionMeasure>
{
    public async Task<Result<VersionMeasure>> HandleAsync(MeasureTemplateVersionQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        VersionMeasure? measure;
        try
        {
            measure = await store.MeasureAsync(query.TemplateId, query.Purpose, query.VersionId, cancellationToken).ConfigureAwait(false);
        }
        catch (TemplateStatementTimeoutException)
        {
            return TemplateVersionLoader.Unavailable; // PRE-TO: 503, no reservation taken
        }

        if (measure is null)
        {
            // createTemplateDraft: a visible template without a published version is the handler's 409, measured as nothing, so
            // the endpoint keys it to the authorized workspace; NotFound stays the authorizer's or a missing template's (§21.6).
            // T03 publishTemplate likewise: a visible template without an open draft is the handler's 404 (or the idempotent
            // replay of a completed publish), so 404/403 here mean only "not visible" or "not authorized" (design T03 §7, MAJOR-1).
            return query.Purpose is VersionPurpose.LatestPublished or VersionPurpose.PublishDraft
                   && await store.FindTemplateAsync(query.TemplateId, cancellationToken).ConfigureAwait(false) is not null
                ? VersionMeasure.None(query.TemplateId)
                : Error.NotFound;
        }

        if (query.Purpose == VersionPurpose.ById && measure.IsDraft && !await authorizer.MayWriteAsync(query.WorkspaceId, cancellationToken).ConfigureAwait(false))
        {
            return Error.Forbidden; // OD-T02-8
        }

        return measure.Size > options.MaxVersionBytes ? TemplateVersionLoader.StoredFault : measure;
    }
}

/// <summary>The load of a gated read after admission (VBM). The load query re-authorizes; a draft by id re-checks write.</summary>
public sealed class LoadTemplateVersionHandler(TemplateVersionLoader loader, TemplateAuthorizer authorizer) : IQueryHandler<LoadTemplateVersionQuery, TemplateVersionDetails>
{
    public async Task<Result<TemplateVersionDetails>> HandleAsync(LoadTemplateVersionQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var loaded = await loader.LoadAsync(query.TemplateId, query.Purpose, query.Verified.VersionId, query.Verified, cancellationToken, query.Exact)
            .ConfigureAwait(false);
        if (!loaded.IsSuccess)
        {
            return loaded.Error;
        }

        if (query.Purpose == VersionPurpose.ById && loaded.Value.Revision.IsDraft
            && !await authorizer.MayWriteAsync(query.WorkspaceId, cancellationToken).ConfigureAwait(false))
        {
            return Error.Forbidden;
        }

        return loader.ReadFields(loaded.Value) is { } fields
            ? TemplateVersionLoader.Details(loaded.Value.Revision, fields)
            : TemplateVersionLoader.StoredFault;
    }
}

/// <summary>listTemplateVersions' metadata query: published versions, keyset over <c>published_at DESC, id DESC</c>.</summary>
public sealed class ListTemplateVersionMeasuresHandler(ITemplateStore store, ICursorProtector cursors, IWorkspaceScope scope, ICurrentActor actor, TemplateAdmissionOptions options)
    : IQueryHandler<ListTemplateVersionMeasuresQuery, Page<VersionMeasure>>
{
    public const string ListName = "template-versions";
    public const string Sort = "published_at.desc,id.desc";

    public async Task<Result<Page<VersionMeasure>>> HandleAsync(ListTemplateVersionMeasuresQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (await store.FindTemplateAsync(query.TemplateId, cancellationToken).ConfigureAwait(false) is null)
        {
            return Error.NotFound;
        }

        var binding = CursorBinding.ForCurrent(scope, actor, ListName, FilterDigest.Compute([new("template", query.TemplateId.ToString("D"))]), Sort);
        var start = CursorPaging.Start(cursors, query.Page, binding);
        if (!start.IsSuccess)
        {
            return start.Error;
        }

        IReadOnlyList<VersionMeasure> rows;
        try
        {
            rows = await store.ListPublishedMeasuresAsync(query.TemplateId, start.Value, query.Page.Limit + 1, cancellationToken).ConfigureAwait(false);
        }
        catch (TemplateStatementTimeoutException)
        {
            return TemplateVersionLoader.Unavailable;
        }

        // Only this page's items: the look-ahead row decides nextCursor, its size is the next page's (§21.6; code review Minor 1).
        if (rows.Take(query.Page.Limit).Any(r => r.Size > options.MaxVersionBytes))
        {
            return TemplateVersionLoader.StoredFault;
        }

        return CursorPaging.ToPage(rows, query.Page.Limit, static m => new KeysetPosition(m.PublishedAt!.Value, m.VersionId), cursors, binding);
    }
}

/// <summary>Metadata canonicalization (OD-T02-14) after validation, and the list filter.</summary>
public static class TemplateMetadata
{
    /// <summary>Canonical name and description (an empty canonical description is stored and emitted as omitted).</summary>
    public static (string? Name, string? Description) Canonical(TemplateEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        string? name = null;
        if (envelope.Name is not null)
        {
            name = TemplateMetadataPolicy.CheckName(envelope.Name, out var n) == FieldViolation.None ? n : throw new InvalidOperationException("The name was not validated.");
        }

        string? description = null;
        if (envelope.DescriptionPresent && envelope.Description is not null)
        {
            description = TemplateMetadataPolicy.CheckDescription(envelope.Description, out var d) == FieldViolation.None
                ? (d.Length == 0 ? null : d)
                : throw new InvalidOperationException("The description was not validated.");
        }

        return (name, description);
    }

    /// <summary>Status: omitted → draft and published (archived excluded); search: ASCII case-folded substring of the name.</summary>
    public static TemplateListFilter Filter(string? status, string? search) =>
        new(status is null ? [TemplateStatus.Draft, TemplateStatus.Published] : [status], search is null ? null : FoldAscii(search));

    /// <summary>ASCII-only lower case, matching PostgreSQL <c>lower(name COLLATE "C")</c> (deterministic, collation-independent).</summary>
    public static string FoldAscii(string text) =>
        string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                span[i] = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
            }
        });
}
