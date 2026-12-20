using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Transactions;

namespace DocRelay.Identity.Application.Sessions;

/// <summary>
/// Sign out of the current business session (I02). <see cref="SessionId"/> is the id the authentication handler put in
/// the principal for this request — server-established, never from the request body.
/// </summary>
public sealed record SignOutCommand(Guid SessionId) : ICommand<bool>;

/// <summary>Only a business actor may sign out, and only its own session (the id comes from its validated principal).</summary>
public sealed class SignOutAuthorizer : IRequestAuthorizer<SignOutCommand>
{
    public Task<AuthorizationDecision> AuthorizeAsync(SignOutCommand request, ICurrentActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return Task.FromResult(actor.Audience == ActorAudience.Business && request.SessionId != Guid.Empty
            ? AuthorizationDecision.Allow()
            : AuthorizationDecision.Deny(Error.Forbidden));
    }
}

/// <summary>
/// Revokes the session in one committed transaction. Zero rows (a concurrent sign-out already revoked it) is still a
/// success; a failure or an ambiguous commit propagates (500) and the caller keeps its cookie.
/// </summary>
public sealed class SignOutHandler(ISessionStore sessions, IControlPlaneTransaction transaction) : ICommandHandler<SignOutCommand, bool>
{
    public async Task<Result<bool>> HandleAsync(SignOutCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
            TransactionOutcome.Commit(await sessions.RevokeAsync(command.SessionId, revokedAt: null, ct).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
    }
}
