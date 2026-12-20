using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Workspaces.Contracts;
using DocRelay.Workspaces.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Workspaces.Infrastructure.Billing;

/// <summary>
/// <see cref="IWorkspaceBillingProfileQuery"/> (B01 §5.3): a plain EF read of the registry row's <c>billing_country</c> through
/// <see cref="WorkspacesDbContext"/>, joined to the caller's active tenant unit of work (same connection and transaction), under
/// RLS <c>tenant_scope</c> and the registry query filter. No lock and no raw SQL; it answers from Workspaces data only (ADR-019
/// §2.5.6) and fails closed without a unit of work or a scope.
/// </summary>
internal sealed class WorkspaceBillingProfileQuery(WorkspacesDbContext db, ITenantUnitOfWork unitOfWork, IWorkspaceScope scope)
    : IWorkspaceBillingProfileQuery
{
    public async Task<WorkspaceBillingProfile?> GetCurrentAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!unitOfWork.IsActive || scope.WorkspaceId is not { } workspaceId)
        {
            throw new InvalidOperationException("The billing profile is read only inside the caller's tenant unit of work.");
        }

        var country = await db.ExecuteInTenantTransactionAsync(ct => db.Registry.AsNoTracking()
            .Where(w => w.Id == workspaceId)
            .Select(static w => w.BillingCountry)
            .SingleOrDefaultAsync(ct), cancellationToken).ConfigureAwait(false);
        return country is null ? null : new WorkspaceBillingProfile(country);
    }
}
