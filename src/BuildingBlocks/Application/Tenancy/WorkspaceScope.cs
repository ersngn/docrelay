namespace DocRelay.BuildingBlocks.Application.Tenancy;

/// <summary>
/// Per-unit-of-work (DI scope) holder of the verified workspace. A scope cannot switch tenants once entered.
/// </summary>
/// <remarks>
/// <para><b>Security contract (ADR-013, mandatory).</b> <see cref="Enter"/> may only be called <b>after</b>
/// application-level authentication and authorization succeeded for this exact workspace: a live,
/// active membership with the required role/assignment (business/platform), or a valid, unexpired,
/// unrevoked recipient grant whose workspace and link epoch match (recipient). Never pass an id taken
/// from a route, query string, header, cookie value or request body without that check; such ids are
/// selectors, not authority (SAD §07, API guide §1).</para>
/// <para>Row-level security and the EF tenant filter only confine data to the workspace that was
/// entered. They do <b>not</b> authenticate the caller, check membership, roles, assignments or
/// download permissions, or decide whether the caller may see that workspace at all. A wrong
/// <see cref="Enter"/> call therefore exposes that whole workspace. Authorization is owned by the
/// identity/workspace stories (I0x, W01, W04) and the API pipeline (F03).</para>
/// </remarks>
public sealed class WorkspaceScope : IWorkspaceScope
{
    private Guid? _workspaceId;

    public Guid? WorkspaceId => _workspaceId;

    public bool HasWorkspace => _workspaceId.HasValue;

    /// <summary>
    /// Enters the workspace for this unit of work. Call only with a workspace id that the caller has
    /// just been authorized for (see remarks); RLS does not replace authentication or authorization.
    /// </summary>
    public void Enter(Guid verifiedWorkspaceId)
    {
        if (verifiedWorkspaceId == Guid.Empty)
        {
            throw new ArgumentException("A verified workspace id is required.", nameof(verifiedWorkspaceId));
        }

        if (_workspaceId is { } current && current != verifiedWorkspaceId)
        {
            throw new InvalidOperationException("The workspace scope is already set to a different workspace; open a new scope instead.");
        }

        _workspaceId = verifiedWorkspaceId;
    }
}
