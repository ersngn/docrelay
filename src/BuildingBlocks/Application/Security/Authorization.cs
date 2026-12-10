using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Tenancy;

namespace DocRelay.BuildingBlocks.Application.Security;

/// <summary>Outcome of an authorizer. Only an allow decision may carry a workspace to enter.</summary>
public sealed record AuthorizationDecision
{
    private AuthorizationDecision(bool isAllowed, Guid? workspaceId, Error? error, bool isWorkspaceBootstrap = false)
    {
        IsAllowed = isAllowed;
        WorkspaceId = workspaceId;
        Error = error;
        IsWorkspaceBootstrap = isWorkspaceBootstrap;
    }

    public bool IsAllowed { get; }

    /// <summary>The workspace the caller was <b>just verified</b> for; entered by <see cref="AuthorizationBehavior{TRequest,TResult}"/>.</summary>
    public Guid? WorkspaceId { get; }

    public Error? Error { get; }

    /// <summary>
    /// True only for <see cref="AllowWorkspaceBootstrap"/>: the workspace was reserved for creation and does not exist yet.
    /// <see cref="AuthorizationBehavior{TRequest,TResult}"/> accepts it only for an <see cref="IWorkspaceBootstrapRequest"/>.
    /// </summary>
    public bool IsWorkspaceBootstrap { get; }

    /// <summary>Allowed without a workspace (for example the caller's own profile).</summary>
    public static AuthorizationDecision Allow() => new(true, null, null);

    /// <summary>
    /// Allowed for exactly this workspace. Return it only after a live membership/role/assignment or a valid
    /// recipient grant was verified for this id (ADR-013 decision 3). A route or body id alone is a selector,
    /// not authority.
    /// </summary>
    public static AuthorizationDecision AllowWorkspace(Guid verifiedWorkspaceId) =>
        verifiedWorkspaceId == Guid.Empty
            ? throw new ArgumentException("A verified workspace id is required.", nameof(verifiedWorkspaceId))
            : new(true, verifiedWorkspaceId, null);

    /// <summary>
    /// Allowed to <b>create</b> exactly this workspace (ADR-015 §5, phase A): the id was just reserved server-side for the
    /// verified actor in a committed control-plane transaction. Returned only by the workspace bootstrap authorizer
    /// (architecture guardrail); the lease token never travels in the decision (ADR-015 A9 R3).
    /// </summary>
    public static AuthorizationDecision AllowWorkspaceBootstrap(Guid reservedWorkspaceId) =>
        reservedWorkspaceId == Guid.Empty
            ? throw new ArgumentException("A reserved workspace id is required.", nameof(reservedWorkspaceId))
            : new(true, reservedWorkspaceId, null, isWorkspaceBootstrap: true);

    /// <summary>Use <see cref="Error.NotFound"/> outside the caller's scope (hides existence), <see cref="Error.Forbidden"/> in scope.</summary>
    public static AuthorizationDecision Deny(Error error) => new(false, null, error ?? throw new ArgumentNullException(nameof(error)));
}

/// <summary>
/// Marker of the one request that creates a workspace (ADR-015 §5): its authorizer reserves the workspace id in the
/// control plane before any tenant scope exists, and its handler owns its tenant transaction (ADR-015 A9, D-21), so
/// <c>TransactionBehavior</c> skips exactly this request type. It is never an <c>IIdempotentCommand</c>.
/// </summary>
public interface IWorkspaceBootstrapRequest;

/// <summary>Exactly one per non-public request type (fail closed). Registered explicitly by the owning module.</summary>
public interface IRequestAuthorizer<in TRequest>
{
    Task<AuthorizationDecision> AuthorizeAsync(TRequest request, ICurrentActor actor, CancellationToken cancellationToken);
}

/// <summary>
/// First pipeline stage. Non-public requests need an authenticated actor and exactly one authorizer;
/// otherwise the request fails closed. On an allow decision with a workspace, this is the <b>only</b>
/// production code that calls <see cref="WorkspaceScope.Enter"/> (architecture guardrail, ADR-014).
/// </summary>
public sealed class AuthorizationBehavior<TRequest, TResult>(
    ICurrentActor actor,
    WorkspaceScope workspaceScope,
    IEnumerable<IRequestAuthorizer<TRequest>> authorizers) : IPipelineBehavior<TRequest, TResult>
    where TRequest : IRequest<TResult>
{
    public async Task<Result<TResult>> HandleAsync(TRequest request, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(next);

        if (request is IPublicRequest)
        {
            return await next(cancellationToken).ConfigureAwait(false);
        }

        if (!actor.IsAuthenticated || string.IsNullOrEmpty(actor.SubjectId) || actor.Audience == ActorAudience.None)
        {
            return Error.AuthRequired;
        }

        var registered = authorizers.ToList();
        if (registered.Count != 1)
        {
            // Zero: nobody decided, so nobody is allowed. More than one: ambiguous policy. Both fail closed.
            return Error.Forbidden;
        }

        var decision = await registered[0].AuthorizeAsync(request, actor, cancellationToken).ConfigureAwait(false);
        if (!decision.IsAllowed)
        {
            return decision.Error ?? Error.Forbidden;
        }

        if (decision.IsWorkspaceBootstrap && request is not IWorkspaceBootstrapRequest)
        {
            // A bootstrap decision enters a workspace that does not exist yet: only the bootstrap request may use it.
            return Error.Forbidden;
        }

        if (decision.WorkspaceId is { } verifiedWorkspaceId)
        {
            workspaceScope.Enter(verifiedWorkspaceId);
        }

        return await next(cancellationToken).ConfigureAwait(false);
    }
}
