namespace DocRelay.Workspaces.Application;

/// <summary>Wire values of the workspace and membership enums (Database Design §09).</summary>
public static class WorkspaceWireValues
{
    public const string Active = "active";
    public const string Owner = "owner";
    public const string Admin = "admin";

    /// <summary><c>workspace.manage</c> (permission matrix): Owner and Admin.</summary>
    public static bool MayManage(string role) => role is Owner or Admin;
}

/// <summary>One entry of the caller's workspace directory (owner decision D-2): only the control-plane directory columns.</summary>
public sealed record DirectoryEntry(Guid Id, string Name, string Status, string Role, string Locale);

/// <summary>
/// The caller's own membership of one workspace as the control plane sees it (<c>membership_self</c>), plus the
/// workspace's status when the directory policy shows it (only while the membership is active); null otherwise.
/// </summary>
public sealed record DirectoryMembership(string Role, string MembershipStatus, string? WorkspaceStatus)
{
    public bool IsActiveMemberOfActiveWorkspace =>
        MembershipStatus == WorkspaceWireValues.Active && WorkspaceStatus == WorkspaceWireValues.Active;
}

/// <summary>
/// The control-plane workspace directory (ADR-015 §4, <c>IMembershipDirectory</c>). Every method runs inside the caller's
/// active control-plane transaction for exactly that user (<c>ForUser</c>, which sets <c>app.user_id</c>); the database
/// policies return only that user's rows whatever the arguments say. It never opens a transaction itself.
/// </summary>
public interface IMembershipDirectory
{
    Task<DirectoryMembership?> FindAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken);

    /// <summary>Active memberships of active workspaces, by workspace id ascending (UUIDv7: creation order), after <paramref name="afterId"/>.</summary>
    Task<IReadOnlyList<DirectoryEntry>> ListAsync(Guid userId, Guid? afterId, int take, CancellationToken cancellationToken);
}

/// <summary>A creation reservation as phase A reads it under its row lock.</summary>
public sealed record ReservationRecord(
    Guid Id, Guid CreatedWorkspaceId, ReadOnlyMemory<byte> RequestHash, string Status, DateTimeOffset? LeaseUntil, DateTimeOffset ExpiresAt);

public sealed record NewReservation(
    Guid Id, Guid UserId, string IdempotencyKey, byte[] RequestHash, Guid CreatedWorkspaceId, Guid LeaseToken,
    DateTimeOffset LeaseUntil, DateTimeOffset ExpiresAt);

/// <summary>
/// <c>workspace.creation_requests</c> for the bootstrap use cases (ADR-015 §3/§5, Amendment A9 R1). Runs inside the
/// caller's control-plane transaction; lock order: the per-user advisory lock, then the reservation row.
/// </summary>
public interface ICreationReservationStore
{
    /// <summary>Transaction-scoped per-user advisory lock (namespaced two-key form); released at commit or rollback.</summary>
    Task LockUserAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>The caller's reservation for this key, locked <c>FOR UPDATE</c>; null when none exists.</summary>
    Task<ReservationRecord?> FindForUpdateAsync(Guid userId, string idempotencyKey, CancellationToken cancellationToken);

    /// <summary>The database clock (<c>clock_timestamp()</c>), read after the locks are held.</summary>
    Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken);

    /// <summary>How many reservations the user created since <paramref name="since"/>, and the oldest of them.</summary>
    Task<(int Count, DateTimeOffset? Oldest)> CountCreatedSinceAsync(Guid userId, DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>Inserts a pending reservation; false when the (user, key) already exists (<c>ON CONFLICT DO NOTHING</c>).</summary>
    Task<bool> TryInsertAsync(NewReservation reservation, CancellationToken cancellationToken);

    /// <summary>Takes over an expired lease of a pending reservation (same reserved id, new token).</summary>
    Task<bool> TakeOverAsync(Guid reservationId, Guid userId, Guid leaseToken, DateTimeOffset leaseUntil, CancellationToken cancellationToken);

    /// <summary>
    /// Marks a pending reservation completed (201). With a <paramref name="leaseToken"/> the update is fenced by it (phase C);
    /// without one it is the phase A repair, which runs only under the row lock after ownership was verified (R5). Both
    /// callers hold the row lock and pass <paramref name="completedAt"/> from <see cref="NowAsync"/> read after it, so the
    /// value is the database clock at the completion, not the transaction start.
    /// </summary>
    Task<bool> CompleteAsync(Guid reservationId, Guid userId, Guid? leaseToken, DateTimeOffset completedAt, CancellationToken cancellationToken);
}

/// <summary>
/// What the tenant plane returns for one workspace, read in its own scope (registry row + the caller's membership). The
/// membership id and version are part of the caller's representation identity (the role is in the view; ADR-023, OD-W02-6).
/// </summary>
public sealed record WorkspaceDetails(
    Guid Id, string Name, string Status, string Role, string MembershipStatus, string Locale, string TimeZone, string BillingCountry,
    string Currency, long Version, Guid MembershipId, long MembershipVersion)
{
    public override string ToString() => $"{nameof(WorkspaceDetails)} {{ {Id} }}";
}

/// <summary>The caller's membership, read with <c>FOR SHARE</c> on the membership row only (W02 §5.2, RS-48).</summary>
public sealed record LockedMembership(Guid Id, string Role, string Status, long Version);

/// <summary>The registry row as locked by <c>FOR NO KEY UPDATE</c> (W02 §5.3, RS-47).</summary>
public sealed record LockedRegistry(
    Guid Id, string Name, string Status, string Locale, string TimeZone, string BillingCountry, string Currency, long Version)
{
    public override string ToString() => $"{nameof(LockedRegistry)} {{ {Id} }}";
}

/// <summary>
/// The workspace settings (<c>SettingsView</c>). <see cref="RetentionDays"/> null = not configured (D-03 open, ADR-023
/// OD-W02-1); <see cref="DefaultReminderPolicyId"/> is null until N02 (OD-W02-2).
/// </summary>
public sealed record SettingsDetails(
    Guid Id, Guid WorkspaceId, string DefaultAccessPolicy, Guid? DefaultReminderPolicyId, int? RetentionDays, long Version);

public sealed record NewWorkspace(
    Guid Id, string Name, string Slug, string Locale, string TimeZone, string BillingCountry, string Currency, string RegionCode,
    Guid OwnerMembershipId, Guid OwnerUserId, Guid SettingsId);

public enum WorkspaceInsertResult
{
    Inserted,

    /// <summary>A registry row with this id (or its slug) already exists: SQLSTATE 23505 on the registry insert only (R8).</summary>
    AlreadyExists,
}

/// <summary>
/// The Workspaces tenant store (phase B and the scoped reads). Its methods run in the scope's tenant transaction: joined when
/// the caller's unit of work is active, standalone otherwise.
/// </summary>
public interface IWorkspaceStore
{
    /// <summary>The scoped workspace and the caller's membership in it, or null when either is missing.</summary>
    Task<WorkspaceDetails?> ReadAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken);

    /// <summary>The registry row first (flushed, because the other rows' foreign keys to it are not deferrable), then the owner membership and the settings.</summary>
    Task<WorkspaceInsertResult> InsertAsync(NewWorkspace workspace, CancellationToken cancellationToken);

    // W02 (design §5.2–§5.4, ADR-023). Every method below joins the operation's tenant unit of work. Lock order (binding):
    // registry → membership → settings; an operation skips locks it does not need but never takes them out of order.

    /// <summary>RS-47: the scoped registry row <c>FOR NO KEY UPDATE</c> (never <c>FOR UPDATE</c>: child inserts take KEY SHARE).</summary>
    Task<LockedRegistry?> LockRegistryAsync(Guid workspaceId, CancellationToken cancellationToken);

    /// <summary>RS-48: the caller's membership <c>FOR SHARE</c>, locking the membership row only (no join).</summary>
    Task<LockedMembership?> LockMembershipAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken);

    /// <summary>The registry status as a plain read (never locked), as the membership guard reads it.</summary>
    Task<string?> ReadStatusAsync(Guid workspaceId, CancellationToken cancellationToken);

    /// <summary>RS-49: the scoped settings row <c>FOR NO KEY UPDATE</c>.</summary>
    Task<SettingsDetails?> LockSettingsAsync(Guid workspaceId, CancellationToken cancellationToken);

    /// <summary>The scoped settings row, plain read.</summary>
    Task<SettingsDetails?> ReadSettingsAsync(Guid workspaceId, CancellationToken cancellationToken);

    /// <summary>RS-50: <c>clock_timestamp()</c>, read after the locks.</summary>
    Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken);

    /// <summary>Conditional update of the three editable registry columns, version + 1; false when the version moved.</summary>
    Task<bool> UpdateRegistryAsync(
        Guid workspaceId, long expectedVersion, string name, string locale, string timeZone, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Conditional update of the two editable settings columns, version + 1; false when the version moved.</summary>
    Task<bool> UpdateSettingsAsync(
        Guid settingsId, long expectedVersion, string defaultAccessPolicy, Guid? defaultReminderPolicyId, DateTimeOffset now,
        CancellationToken cancellationToken);
}

/// <summary>Structured, identifier-only diagnostics of the bootstrap flow (stable event ids; no names, keys or tokens).</summary>
public interface IWorkspaceBootstrapLog
{
    void CompletionFenceMissed(Guid reservationId);

    void CompletionFailed(Guid reservationId, string errorType);

    void CreationRaceLost(Guid workspaceId);
}
