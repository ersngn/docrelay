using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Domain.Templates;

namespace DocRelay.Templates.Application.Templates;

/// <summary>One field row to insert: canonical strings only (codec outcome or stored-reader output, O-ALL-1).</summary>
public sealed record NewTemplateField(string FieldKey, string Label, string? HelpText, string TypeWireValue, bool IsRequired, int Position, string CanonicalConfigJson)
{
    public override string ToString() => $"{nameof(NewTemplateField)} {{ Position = {Position} }}";
}

/// <summary>A version loaded by the conditioned statement: its row and its stored field columns, in position order.</summary>
public sealed record LoadedTemplateVersion(TemplateRevision Revision, IReadOnlyList<StoredRequirementFieldColumns> Fields)
{
    public override string ToString() => $"{nameof(LoadedTemplateVersion)} {{ {Revision.Id} }}";
}

/// <summary>
/// duplicateTemplate's source (design T03 §14.5): one committed state of the selected revision V with the name of that same
/// snapshot (V's name snapshot when published, else the template's name), read by one conditioned statement.
/// </summary>
public sealed record LoadedTemplateSource(LoadedTemplateVersion Version, string Name)
{
    public override string ToString() => $"{nameof(LoadedTemplateSource)} {{ {Version.Revision.Id} }}";
}

/// <summary>The effective list predicates (bound into the cursor digest).</summary>
public sealed record TemplateListFilter(IReadOnlyList<string> Statuses, string? FoldedSearch)
{
    public override string ToString() => $"{nameof(TemplateListFilter)} {{ redacted }}";
}

/// <summary>A Templates read statement (size statement, conditioned load, page measures) exceeded its timeout: 503.</summary>
public sealed class TemplateStatementTimeoutException : Exception
{
    public TemplateStatementTimeoutException()
    {
    }

    public TemplateStatementTimeoutException(string message)
        : base(message)
    {
    }

    public TemplateStatementTimeoutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public enum DraftInsertResult
{
    Inserted,

    /// <summary>SQLSTATE 23505 on the open-draft index only: 409 <c>STATE_CONFLICT</c> with rollback.</summary>
    OpenDraftExists,
}

/// <summary>
/// Templates persistence (Templates.Infrastructure). Every method runs in the scope's tenant transaction for the entered
/// workspace (joining the operation's unit of work when one is active). Raw SQL, each an inventory row: RS-40 template lock,
/// RS-41 draft lock, RS-42 clock, the size statements and the conditioned load (VBM).
/// </summary>
public interface ITemplateStore
{
    /// <summary>RS-42: <c>clock_timestamp()</c>, read after the lock waits.</summary>
    Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken);

    /// <summary>RS-40: the template row <c>FOR NO KEY UPDATE</c>, or null.</summary>
    Task<Template?> LockTemplateAsync(Guid templateId, CancellationToken cancellationToken);

    /// <summary>RS-41: the open draft row <c>FOR UPDATE</c> (never a published row, RR-4), or null.</summary>
    Task<TemplateRevision?> LockDraftAsync(Guid templateId, CancellationToken cancellationToken);

    /// <summary>The open draft row (plain read; under the template lock in writes).</summary>
    Task<TemplateRevision?> FindDraftAsync(Guid templateId, CancellationToken cancellationToken);

    Task<int> MaxRevisionAsync(Guid templateId, CancellationToken cancellationToken);

    Task InsertTemplateAsync(Template template, TemplateRevision draft, IReadOnlyList<NewTemplateField> fields, CancellationToken cancellationToken);

    /// <summary>Insert a new draft and its fields; the open-draft 23505 becomes <see cref="DraftInsertResult.OpenDraftExists"/>.</summary>
    Task<DraftInsertResult> InsertDraftAsync(TemplateRevision draft, IReadOnlyList<NewTemplateField> fields, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the draft's fields and bumps its counter in one unit of work: delete, insert, then the conditional
    /// <c>version + 1 WHERE version = current</c>. False when that update matched no row (stale, 412).
    /// </summary>
    Task<bool> ReplaceFieldsAsync(TemplateRevision draft, IReadOnlyList<NewTemplateField> fields, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The conditional template update (name, version, updated_at) <c>WHERE version = current</c>; false when stale.</summary>
    Task<bool> UpdateTemplateAsync(Template current, Template next, CancellationToken cancellationToken);

    Task TouchTemplateAsync(Guid templateId, DateTimeOffset now, CancellationToken cancellationToken);

    Task UpdateDraftDescriptionAsync(Guid draftId, string? description, CancellationToken cancellationToken);

    /// <summary>The <c>TemplateView</c> data of one template (one statement), or null.</summary>
    Task<TemplateDetails?> FindTemplateAsync(Guid templateId, CancellationToken cancellationToken);

    /// <summary>Keyset page over <c>updated_at DESC, id DESC</c>, strictly after <paramref name="after"/>.</summary>
    Task<IReadOnlyList<TemplateDetails>> ListTemplatesAsync(TemplateListFilter filter, KeysetPosition? after, int take, CancellationToken cancellationToken);

    /// <summary>The size statement (VBM rule 3): counter and emitted size of the addressed version, or null when not visible.</summary>
    Task<VersionMeasure?> MeasureAsync(Guid templateId, VersionPurpose purpose, Guid? versionId, CancellationToken cancellationToken);

    /// <summary>
    /// The conditioned load (VBM rule 2): one non-locking statement that returns the version row and its fields only if the
    /// row's counter equals <paramref name="counter"/> (and, for published purposes, it is published). Null: changed or not
    /// visible; nothing was materialized. A version with no field returns its row and an empty list.
    /// </summary>
    Task<LoadedTemplateVersion?> LoadIfCounterAsync(Guid templateId, Guid versionId, long counter, bool publishedOnly, CancellationToken cancellationToken);

    /// <summary>A page of published versions' measures, keyset over <c>published_at DESC, id DESC</c>.</summary>
    Task<IReadOnlyList<VersionMeasure>> ListPublishedMeasuresAsync(Guid templateId, KeysetPosition? after, int take, CancellationToken cancellationToken);

    /// <summary>T03 publish rule: whether the version has at least one required field (no field data materialized).</summary>
    Task<bool> HasRequiredFieldAsync(Guid versionId, CancellationToken cancellationToken);

    /// <summary>
    /// T03 publish (I-2): the conditional promotion of the open draft in place: status, <c>published_at</c>, the name snapshot
    /// and <c>version + 1</c> <c>WHERE id AND version = current AND status = 'draft'</c>; false when stale (412).
    /// </summary>
    Task<bool> PromoteDraftAsync(TemplateRevision draft, TemplateRevision promoted, string nameSnapshot, CancellationToken cancellationToken);

    /// <summary>
    /// T03 publish and archive: the conditional template state update (status, pointer, version, updated_at)
    /// <c>WHERE id AND version = current</c>; false when stale (412).
    /// </summary>
    Task<bool> UpdateTemplateStateAsync(Template current, Template next, CancellationToken cancellationToken);

    /// <summary>
    /// T03 duplicate (design T03 §14.5, RS-46): the duplicate-only conditioned load: V's row, its fields and the name of the
    /// same snapshot in one non-locking statement, only if V's counter equals <paramref name="counter"/>; null when changed or
    /// not visible (an INNER join to the template, so an invisible template returns nothing).
    /// </summary>
    Task<LoadedTemplateSource?> LoadSourceIfCounterAsync(Guid templateId, Guid versionId, long counter, CancellationToken cancellationToken);
}

/// <summary>
/// The Templates admission policy (design §10.3, §21.4, §22.16): reservation functions and S_max. The defaults below are
/// provisional test values. The owner-approved development configuration (option 2, T02-T01 closeout 2026-12-16) is the
/// API's <c>appsettings.Development.json</c>; no production value is approved.
/// </summary>
public sealed class TemplateAdmissionOptions
{
    public const string Section = "Templates:Admission";
    public const string Pool = "templates";

    /// <summary>C-9: exactly 16 777 216 bytes read (not configurable).</summary>
    public const long C9Bytes = 16L * 1024 * 1024;

    /// <summary>OD-T02-19: the updateTemplateMetadata body limit, exactly 32 768 bytes (not configurable).</summary>
    public const int MetadataBodyBytes = 32 * 1024;

    public double WriteK { get; set; } = 6;

    public long WriteC { get; set; } = 1024 * 1024;

    public double ReadK { get; set; } = 6;

    public long ReadC { get; set; } = 1024 * 1024;

    /// <summary>R_max: the cap of R(n) and the unknown-length reservation.</summary>
    public long MaxReservationBytes { get; set; } = 112L * 1024 * 1024;

    /// <summary>S_max: the largest emitted size of a legitimate version (a larger stored version is a stored fault, 500).</summary>
    public long MaxVersionBytes { get; set; } = 16L * 1024 * 1024; // provisional; FEAS-6 needs <= (300 s - 30 s) x 64 KiB/s

    /// <summary>K: VBM attempts.</summary>
    public int LoadAttempts { get; set; } = 3;

    /// <summary>T_resp_max (OD-T02-20: never below 300 s without reopening the decision).</summary>
    public TimeSpan ResponseDeadlineMax { get; set; } = TimeSpan.FromSeconds(300);

    /// <summary>T_pre_max: admission to the first response byte of a version page.</summary>
    public TimeSpan PreHeaderDeadline { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The body and response rate of the proportional deadlines: 30 s + bytes ÷ 64 KiB/s.</summary>
    public long MinimumBytesPerSecond { get; set; } = 64 * 1024;

    public TimeSpan DeadlineGrace { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The proportional deadline, capped by T_resp_max (design §10.4, §21.5 D).</summary>
    public TimeSpan ResponseDeadline(long bytes)
    {
        var proportional = DeadlineGrace + TimeSpan.FromSeconds((double)bytes / MinimumBytesPerSecond);
        return proportional < ResponseDeadlineMax ? proportional : ResponseDeadlineMax;
    }

    /// <summary>The absolute request-body deadline: 30 s + declared (or budget) bytes ÷ 64 KiB/s (§10.5 row 4).</summary>
    public TimeSpan BodyDeadline(long bytes) => DeadlineGrace + TimeSpan.FromSeconds((double)bytes / MinimumBytesPerSecond);

    /// <summary>
    /// FEAS-6 (startup): T_resp_max ≥ 30 s + S_max ÷ 64 KiB/s, so a single maximal version keeps the 64 KiB/s guarantee; and
    /// OD-T02-20's floor of 300 s. A violation refuses to start.
    /// </summary>
    public void EnsureFeasible()
    {
        if (ResponseDeadlineMax < DeadlineGrace + TimeSpan.FromSeconds((double)MaxVersionBytes / MinimumBytesPerSecond))
        {
            throw new InvalidOperationException("FEAS-6: T_resp_max must be at least 30 s + S_max / 64 KiB/s.");
        }

        if (ResponseDeadlineMax < TimeSpan.FromSeconds(300))
        {
            throw new InvalidOperationException("OD-T02-20: T_resp_max may not be below 300 s without reopening the decision.");
        }

        if (MaxReservationBytes < ReadReservation(MaxVersionBytes) || MaxReservationBytes < WriteReservation(C9Bytes) || LoadAttempts < 1)
        {
            throw new InvalidOperationException("R_max must cover R(S_max) and R(C-9); K must be at least 1.");
        }
    }

    /// <summary>
    /// R_top of the Templates routes (design §21.5 A): the largest of R(C-9), the unknown-length R_max and R(S_max). Registered
    /// as the pool demand that startup feasibility checks (FEAS-1, code review M-1).
    /// </summary>
    public long LargestReservationBytes => Math.Max(MaxReservationBytes, Math.Max(WriteReservation(C9Bytes), ReadReservation(MaxVersionBytes)));

    /// <summary>The <c>Retry-After</c> of a 429 or 503 from admission: the bounded wait rounded up (2 s, provisional).</summary>
    public int RetryAfterSeconds { get; set; } = 2;

    /// <summary>R(Content-Length), or R_max when the length is unknown (no growth top-ups, §10.3).</summary>
    public long WriteReservationFor(long? declaredLength) => declaredLength is { } n ? WriteReservation(n) : MaxReservationBytes;

    public long WriteReservation(long bytes) => Math.Min((long)Math.Ceiling(WriteK * bytes) + WriteC, MaxReservationBytes);

    public long ReadReservation(long size) => Math.Min((long)Math.Ceiling(ReadK * size) + ReadC, MaxReservationBytes);
}
