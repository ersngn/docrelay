using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Workspaces.Application;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DocRelay.Workspaces.Infrastructure.Persistence;

/// <summary>
/// <see cref="IWorkspaceStore"/> on <see cref="WorkspacesDbContext"/> (<c>docrelay_app</c>, the scoped tenant transaction).
/// Everything is confined to the entered workspace by <c>tenant_scope</c> and the EF filters.
/// </summary>
internal sealed class WorkspaceStore(WorkspacesDbContext db) : IWorkspaceStore
{
    public Task<WorkspaceDetails?> ReadAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(async ct =>
        {
            var row = await (
                    from w in db.Registry.AsNoTracking()
                    join m in db.Memberships.AsNoTracking() on w.Id equals m.WorkspaceId
                    where w.Id == workspaceId && m.UserId == userId
                    select new { Workspace = w, m.Role, m.Status, m.Version })
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            return row is null
                ? null
                : new WorkspaceDetails(
                    row.Workspace.Id, row.Workspace.Name, WorkspacesDbContext.StatusWire(row.Workspace.Status), row.Role, row.Status,
                    row.Workspace.Locale, row.Workspace.TimeZone, row.Workspace.BillingCountry, row.Workspace.Currency,
                    row.Workspace.Version, row.Version);
        }, cancellationToken);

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
}
