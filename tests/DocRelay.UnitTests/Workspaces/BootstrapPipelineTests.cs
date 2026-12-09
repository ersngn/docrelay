using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;

namespace DocRelay.UnitTests.Workspaces;

/// <summary>
/// The two pipeline rules W01 adds (ADR-015 §5 step 4, A9; owner decision D-21; §10.35): a bootstrap decision enters a scope
/// only for an <see cref="IWorkspaceBootstrapRequest"/>, exactly once; and <see cref="TransactionBehavior{TRequest,TResult}"/>
/// skips exactly that request type while every ordinary scoped command still runs in its unit of work.
/// </summary>
public sealed class BootstrapPipelineTests
{
    private static readonly Guid Reserved = Guid.CreateVersion7();

    private sealed record OrdinaryCommand : ICommand<bool>;

    private sealed record BootstrapCommand : ICommand<bool>, IWorkspaceBootstrapRequest;

    private sealed record OrdinaryQuery : IQuery<bool>;

    private sealed class Actor : ICurrentActor
    {
        public bool IsAuthenticated => true;

        public ActorAudience Audience => ActorAudience.Business;

        public string? SubjectId => Guid.CreateVersion7().ToString();
    }

    private sealed class Decides<TRequest>(AuthorizationDecision decision) : IRequestAuthorizer<TRequest>
    {
        public Task<AuthorizationDecision> AuthorizeAsync(TRequest request, ICurrentActor actor, CancellationToken cancellationToken) => Task.FromResult(decision);
    }

    private sealed class RecordingUnitOfWork : ITenantUnitOfWork
    {
        public int Executions { get; private set; }

        public bool IsAvailable => true;

        public bool IsActive => false;

        public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken)
        {
            Executions++;
            return (await work(cancellationToken)).Value;
        }
    }

    private static Task<Result<bool>> Next(CancellationToken _) => Task.FromResult<Result<bool>>(true);

    [Fact]
    public async Task A_bootstrap_decision_is_refused_for_an_ordinary_request_and_enters_no_scope()
    {
        var scope = new WorkspaceScope();
        var behavior = new AuthorizationBehavior<OrdinaryCommand, bool>(new Actor(), scope,
            [new Decides<OrdinaryCommand>(AuthorizationDecision.AllowWorkspaceBootstrap(Reserved))]);

        var result = await behavior.HandleAsync(new OrdinaryCommand(), Next, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCodes.Forbidden, result.Error.Code);
        Assert.Null(scope.WorkspaceId);
    }

    [Fact]
    public async Task A_bootstrap_decision_enters_the_reserved_scope_once_and_cannot_switch()
    {
        var scope = new WorkspaceScope();
        var behavior = new AuthorizationBehavior<BootstrapCommand, bool>(new Actor(), scope,
            [new Decides<BootstrapCommand>(AuthorizationDecision.AllowWorkspaceBootstrap(Reserved))]);

        Assert.True((await behavior.HandleAsync(new BootstrapCommand(), Next, CancellationToken.None)).IsSuccess);
        Assert.Equal(Reserved, scope.WorkspaceId);
        Assert.Throws<InvalidOperationException>(() => scope.Enter(Guid.CreateVersion7())); // §10.35: no second, different Enter
        Assert.Throws<ArgumentException>(() => AuthorizationDecision.AllowWorkspaceBootstrap(Guid.Empty));
        Assert.True(AuthorizationDecision.AllowWorkspaceBootstrap(Reserved).IsWorkspaceBootstrap);
        Assert.False(AuthorizationDecision.AllowWorkspace(Reserved).IsWorkspaceBootstrap);
    }

    [Fact]
    public async Task The_transaction_behavior_skips_only_the_bootstrap_request()
    {
        var scope = new WorkspaceScope();
        scope.Enter(Reserved);

        var ordinary = new RecordingUnitOfWork();
        Assert.True((await new TransactionBehavior<OrdinaryCommand, bool>(ordinary, scope).HandleAsync(new OrdinaryCommand(), Next, CancellationToken.None)).IsSuccess);
        Assert.Equal(1, ordinary.Executions); // ordinary scoped commands still run in the unit of work

        var bootstrap = new RecordingUnitOfWork();
        Assert.True((await new TransactionBehavior<BootstrapCommand, bool>(bootstrap, scope).HandleAsync(new BootstrapCommand(), Next, CancellationToken.None)).IsSuccess);
        Assert.Equal(0, bootstrap.Executions); // the handler owns phases B and C

        var query = new RecordingUnitOfWork();
        Assert.True((await new TransactionBehavior<OrdinaryQuery, bool>(query, scope).HandleAsync(new OrdinaryQuery(), Next, CancellationToken.None)).IsSuccess);
        Assert.Equal(0, query.Executions);
    }
}
