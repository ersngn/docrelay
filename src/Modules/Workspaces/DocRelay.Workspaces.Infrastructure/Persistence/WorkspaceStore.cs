using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Workspaces.Application;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DocRelay.Workspaces.Infrastructure.Persistence;

/// <summary>
/// <see cref="IWorkspaceStore"/> on <see cref="WorkspacesDbContext"/> (<c>docrelay_app</c>, the scoped tenant transaction).
/// Everything is confined to the entered workspace by <c>tenant_scope</c> and the EF filters. W02 raw SQL (inventory):
/// <list type="bullet">
/// <item>RS-47 <see cref="LockRegistryAsync"/>: the registry row <c>FOR NO KEY UPDATE</c> (first in the lock order).</item>
/// <item>RS-48 <see cref="LockMembershipAsync"/>: the caller's membership <c>FOR SHARE</c>, membership row only (second).</item>
/// <item>RS-49 <see cref="LockSettingsAsync"/>: the settings row <c>FOR NO KEY UPDATE</c> (third).</item>
/// <item>RS-50 <see cref="NowAsync"/>: <c>SELECT clock_timestamp()</c>, after the locks.</item>
/// </list>
/// The two writes are EF <c>ExecuteUpdateAsync</c> with the version predicate: explicit SET lists of granted columns only, no
/// <c>RETURNING</c> (standards §7).
/// </summary>
internal sealed class WorkspaceStore(WorkspacesDbContext db, ITenantUnitOfWork unitOfWork) : IWorkspaceStore
{
    /// <summary>
    /// A row lock outside the operation's unit of work would be its own committed transaction and release at once (code review
    /// m-4): the W02 lock statements fail closed instead, as the membership guard does.
    /// </summary>
    private void RequireUnitOfWork()
    {
        if (!unitOfWork.IsActive)
        {
            throw new InvalidOperationException("W02 row locks run only inside the operation's tenant unit of work.");
        }
    }

    public Task<WorkspaceDetails?> ReadAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(async ct =>
        {
            var row = await (
                    from w in db.Registry.AsNoTracking()
                    join m in db.Memberships.AsNoTracking() on w.Id equals m.WorkspaceId
                    where w.Id == workspaceId && m.UserId == userId
                    select new { Workspace = w, MembershipId = m.Id, m.Role, m.Status, m.Version })
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            return row is null
                ? null
                : new WorkspaceDetails(
                    row.Workspace.Id, row.Workspace.Name, WorkspacesDbContext.StatusWire(row.Workspace.Status), row.Role, row.Status,
                    row.Workspace.Locale, row.Workspace.TimeZone, row.Workspace.BillingCountry, row.Workspace.Currency,
                    row.Workspace.Version, row.MembershipId, row.Version);
        }, cancellationToken);

    public Task<LockedRegistry?> LockRegistryAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        RequireUnitOfWork();
        return db.ExecuteInTenantTransactionAsync(async ct =>
        {
            var rows = await db.Database.SqlQuery<RegistryLockRow>($"""
                    SELECT id AS "Id", name AS "Name", status AS "Status", locale AS "Locale", time_zone AS "TimeZone",
                           billing_country AS "BillingCountry", currency AS "Currency", version AS "Version"
                    FROM workspace.workspaces WHERE id = {workspaceId} FOR NO KEY UPDATE
                    """).ToListAsync(ct).ConfigureAwait(false);
            return rows is [var r]
                ? new LockedRegistry(r.Id, r.Name, r.Status, r.Locale, r.TimeZone, r.BillingCountry, r.Currency, r.Version)
                : null;
        }, cancellationToken);
    }

    public Task<LockedMembership?> LockMembershipAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken)
    {
        RequireUnitOfWork();
        return db.ExecuteInTenantTransactionAsync(async ct =>
        {
            var rows = await db.Database.SqlQuery<MembershipLockRow>($"""
                    SELECT id AS "Id", role AS "Role", status AS "Status", version AS "Version"
                    FROM workspace.memberships WHERE workspace_id = {workspaceId} AND user_id = {userId} FOR SHARE
                    """).ToListAsync(ct).ConfigureAwait(false);
            return rows is [var r] ? new LockedMembership(r.Id, r.Role, r.Status, r.Version) : null;
        }, cancellationToken);
    }

    public Task<string?> ReadStatusAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(async ct =>
        {
            var status = await db.Registry.AsNoTracking()
                .Where(w => w.Id == workspaceId)
                .Select(static w => (WorkspaceRegistryStatus?)w.Status)
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            return status is { } value ? WorkspacesDbContext.StatusWire(value) : null;
        }, cancellationToken);

    public Task<SettingsDetails?> LockSettingsAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        RequireUnitOfWork();
        return db.ExecuteInTenantTransactionAsync(async ct =>
        {
            var rows = await db.Database.SqlQuery<SettingsLockRow>($"""
                    SELECT id AS "Id", workspace_id AS "WorkspaceId", default_access_policy AS "DefaultAccessPolicy",
                           default_reminder_policy_id AS "DefaultReminderPolicyId", retention_days AS "RetentionDays", version AS "Version"
                    FROM workspace.settings WHERE workspace_id = {workspaceId} FOR NO KEY UPDATE
                    """).ToListAsync(ct).ConfigureAwait(false);
            return rows is [var r]
                ? new SettingsDetails(r.Id, r.WorkspaceId, r.DefaultAccessPolicy, r.DefaultReminderPolicyId, r.RetentionDays, r.Version)
                : null;
        }, cancellationToken);
    }

    public Task<SettingsDetails?> ReadSettingsAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(ct => db.Settings.AsNoTracking()
            .Where(s => s.WorkspaceId == workspaceId)
            .Select(static s => new SettingsDetails(s.Id, s.WorkspaceId, s.DefaultAccessPolicy, s.DefaultReminderPolicyId, s.RetentionDays, s.Version))
            .SingleOrDefaultAsync(ct), cancellationToken);

    public Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(ct =>
            db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct), cancellationToken);

    public Task<bool> UpdateRegistryAsync(
        Guid workspaceId, long expectedVersion, string name, string locale, string timeZone, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(async ct => await db.Registry
            .Where(w => w.Id == workspaceId && w.Version == expectedVersion)
            .ExecuteUpdateAsync(u => u
                .SetProperty(w => w.Name, name)
                .SetProperty(w => w.Locale, locale)
                .SetProperty(w => w.TimeZone, timeZone)
                .SetProperty(w => w.Version, expectedVersion + 1)
                .SetProperty(w => w.UpdatedAt, now), ct).ConfigureAwait(false) == 1, cancellationToken);

    public Task<bool> UpdateSettingsAsync(
        Guid settingsId, long expectedVersion, string defaultAccessPolicy, Guid? defaultReminderPolicyId, DateTimeOffset now,
        CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(async ct => await db.Settings
            .Where(s => s.Id == settingsId && s.Version == expectedVersion)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.DefaultAccessPolicy, defaultAccessPolicy)
                .SetProperty(s => s.DefaultReminderPolicyId, defaultReminderPolicyId)
                .SetProperty(s => s.Version, expectedVersion + 1)
                .SetProperty(s => s.UpdatedAt, now), ct).ConfigureAwait(false) == 1, cancellationToken);

    public async Task<WorkspaceInsertResult> InsertAsync(NewWorkspace workspace, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        try
        {
            // The registry row first and flushed on its own: the membership, settings and messaging foreign keys to it are
            // not deferrable, and its insert is the duplicate-creation arbiter (ADR-015 §5, A9 R8).
            await db.ExecuteInTenantTransactionAsync(async ct =>
            {
                db.Registry.Add(new WorkspaceRegistryRow
                {
                    Id = workspace.Id,
                    Name = workspace.Name,
                    Slug = workspace.Slug,
                    Status = WorkspaceRegistryStatus.Active,
                    Locale = workspace.Locale,
                    TimeZone = workspace.TimeZone,
                    BillingCountry = workspace.BillingCountry,
                    Currency = workspace.Currency,
                    RegionCode = workspace.RegionCode,
                });
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException error) when (IsRegistryUniqueViolation(error))
        {
            // Caught outside the join: the failed statement aborted the tenant transaction, so nothing else may run in it;
            // the caller returns a rollback outcome. Only SQLSTATE 23505 on the registry is mapped; anything else propagates.
            db.ChangeTracker.Clear();
            return WorkspaceInsertResult.AlreadyExists;
        }

        await db.ExecuteInTenantTransactionAsync(async ct =>
        {
            db.Memberships.Add(new MembershipRow
            {
                Id = workspace.OwnerMembershipId,
                WorkspaceId = workspace.Id,
                UserId = workspace.OwnerUserId,
                Role = WorkspaceWireValues.Owner,
                Status = WorkspaceWireValues.Active,
            });
            db.Settings.Add(new SettingsRow
            {
                Id = workspace.SettingsId,
                WorkspaceId = workspace.Id,
                Locale = workspace.Locale,
                RetentionDays = null,
                LinkTtlHours = null,
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        return WorkspaceInsertResult.Inserted;
    }

    private static bool IsRegistryUniqueViolation(DbUpdateException error) =>
        error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } postgres
        && postgres.SchemaName == WorkspacesDbContext.SchemaName
        && postgres.TableName == WorkspacesDbContext.RegistryTableName;

    private sealed record RegistryLockRow(
        Guid Id, string Name, string Status, string Locale, string TimeZone, string BillingCountry, string Currency, long Version);

    private sealed record MembershipLockRow(Guid Id, string Role, string Status, long Version);

    private sealed record SettingsLockRow(
        Guid Id, Guid WorkspaceId, string DefaultAccessPolicy, Guid? DefaultReminderPolicyId, int? RetentionDays, long Version);
}
