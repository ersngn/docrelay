using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.Workspaces.Contracts;

namespace DocRelay.Templates.Application.Templates;

/// <summary>
/// The preliminary membership lookup's query (OD-T02-17, design §10.5 row 6, §22.5): admission accounting only, never
/// authorization. It runs in the coalescer's own DI scope; the access port derives the user from the request that launched
/// it, never <c>WorkspaceScope.Enter</c>. Endpoints call this service, not Workspaces.Contracts.
/// </summary>
public static class TemplateMembershipLookup
{
    public static Func<IServiceProvider, CancellationToken, Task<MembershipLookupResult>> For(Guid workspaceId) =>
        async (services, cancellationToken) =>
        {
            var access = (IWorkspaceAccessQuery?)services.GetService(typeof(IWorkspaceAccessQuery))
                ?? throw new InvalidOperationException("The workspace access query is not registered.");
            var membership = await access.FindForCurrentUserAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            return membership is { IsActiveMemberOfActiveWorkspace: true } ? MembershipLookupResult.Member : MembershipLookupResult.NotMember;
        };
}
