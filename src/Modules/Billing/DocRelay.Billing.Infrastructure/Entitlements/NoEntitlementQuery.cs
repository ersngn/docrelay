using DocRelay.Billing.Contracts;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;

namespace DocRelay.Billing.Infrastructure.Entitlements;

/// <summary>
/// The fail-closed default until B01 (ADR-015 §7, ENT-00): None for every workspace and dimension; reads no data. Outside an
/// active tenant unit of work, or without an entered workspace, it throws (a bypass of the transaction boundary is a 500, never
/// an answer). The port cannot tell the command's joinable unit of work from a standalone tenant transaction; the only command
/// that can be in one (the workspace bootstrap request) may not call the port (ENT-00 ARCH-E3; security review m1).
/// </summary>
public sealed class NoEntitlementQuery(ITenantUnitOfWork unitOfWork, IWorkspaceScope scope) : IEntitlementQuery
{
    public Task<EntitlementDecision> CheckAsync(EntitlementDimension dimension, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dimension);
        cancellationToken.ThrowIfCancellationRequested();
        if (!unitOfWork.IsActive || scope.WorkspaceId is null)
        {
            throw new InvalidOperationException("Entitlements are evaluated only inside the operation's tenant unit of work.");
        }

        return Task.FromResult(EntitlementDecision.None);
    }
}
