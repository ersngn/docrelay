// Reference snippets, not a compiled project. Use in each module's composition root.
#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
namespace DocRelay.DatabaseReference;

// Global Identity only; no workspace roles in Identity claims/roles.
public sealed class ApplicationUser : IdentityUser<Guid>
{
    public string DisplayName { get; set; } = "";
    public string Locale { get; set; } = "en";
    public string TimeZone { get; set; } = "UTC";
    public DateTimeOffset CreatedAt { get; set; }
}
// Map four framework tables in IdentityUserContext<ApplicationUser, Guid> and use
// snake_case naming conventions consistently; inspect generated migrations.
// Store platform admin assignments separately, enforce scoped authorization.
public interface IWorkspaceContext { Guid VerifiedWorkspaceId { get; } }
public static class TenantTransaction
{
    // Caller has already verified membership or grant; do not accept raw route IDs.
    // Do not nest. Run the whole delegate on the same connection + transaction.
    // When enabling provider retries, wrap this complete unit in the execution strategy.
    public static async Task<TResult> ExecuteAsync<TResult>(DbContext db,
        IWorkspaceContext workspace, Func<CancellationToken, Task<TResult>> work,
        CancellationToken ct)
    {
        var id = workspace.VerifiedWorkspaceId;
        if (id == Guid.Empty) throw new InvalidOperationException("No verified workspace");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT set_config('app.workspace_id', {id.ToString()}, true)", ct);
        var result = await work(ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }
}
// Use a per-context captured WorkspaceId in query filters (not a captured singleton).
// b.HasQueryFilter(x => x.WorkspaceId == CurrentWorkspaceId);
// Increase Version on mutation before SaveChanges; compare expected version on command.
// Multi-context units: share DbConnection + DbTransaction explicitly, via UseTransaction.
// RLS, registry FK and additional enum checks are migration SQL, not EF convention.
