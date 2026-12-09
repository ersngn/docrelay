using DocRelay.Workspaces.Application;
using DocRelay.Workspaces.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Workspaces.Infrastructure.Directory;

/// <summary>
/// <see cref="IMembershipDirectory"/> on <see cref="WorkspaceControlDbContext"/> (<c>docrelay_control</c>). The database
/// returns only the transaction user's rows (<c>membership_self</c>) and the registry rows of workspaces where that user's
/// membership is active (<c>workspace_member_directory</c>); the explicit user filters below are defense in depth. Only the
/// granted directory columns are read.
/// </summary>
internal sealed class MembershipDirectory(WorkspaceControlDbContext db) : IMembershipDirectory
{
    public async Task<DirectoryMembership?> FindAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken)
    {
        var row = await (
                from m in db.DirectoryMemberships.AsNoTracking()
                where m.UserId == userId && m.WorkspaceId == workspaceId
                join w in db.DirectoryWorkspaces.AsNoTracking() on m.WorkspaceId equals w.Id into visible
                from w in visible.DefaultIfEmpty()
                select new { m.Role, m.Status, WorkspaceStatus = w == null ? null : w.Status })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null ? null : new DirectoryMembership(row.Role, row.Status, row.WorkspaceStatus);
    }

    public async Task<IReadOnlyList<DirectoryEntry>> ListAsync(Guid userId, Guid? afterId, int take, CancellationToken cancellationToken)
    {
        var query =
            from m in db.DirectoryMemberships.AsNoTracking()
            where m.UserId == userId && m.Status == WorkspaceWireValues.Active
            join w in db.DirectoryWorkspaces.AsNoTracking() on m.WorkspaceId equals w.Id
            where w.Status == WorkspaceWireValues.Active
            select new { w.Id, w.Name, w.Status, m.Role, w.Locale };
        if (afterId is { } after)
        {
            query = query.Where(e => e.Id > after);
        }

        var rows = await query.OrderBy(static e => e.Id).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.ConvertAll(static e => new DirectoryEntry(e.Id, e.Name, e.Status, e.Role, e.Locale));
    }
}
