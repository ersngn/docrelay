using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Workspaces.Application;
using DocRelay.Workspaces.Application.Workspaces;

namespace DocRelay.UnitTests.Workspaces;

/// <summary>
/// The membership authorizer of workspace reads on its own (design I-4; ADR-015 §4): the route id is only a selector, the
/// decision comes from the caller's current directory entry, and the user is the verified business subject. The handler's
/// in-scope re-check is a second, independent guard; this proves the first one does not rely on it.
/// </summary>
public sealed class WorkspaceMemberAuthorizerTests
{
    private static readonly Guid User = Guid.CreateVersion7();
    private static readonly Guid Workspace = Guid.CreateVersion7();

    private sealed class Actor(ActorAudience audience, string? subject) : ICurrentActor
    {
        public bool IsAuthenticated => subject is not null;

        public ActorAudience Audience => audience;

        public string? SubjectId => subject;
    }

    private sealed class Directory(DirectoryMembership? membership) : IMembershipDirectory
    {
        public List<(Guid User, Guid Workspace)> Lookups { get; } = [];

        public Task<DirectoryMembership?> FindAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken)
        {
            Lookups.Add((userId, workspaceId));
            return Task.FromResult(membership);
        }

        public Task<IReadOnlyList<DirectoryEntry>> ListAsync(Guid userId, Guid? afterId, int take, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class Transaction : IControlPlaneTransaction
    {
        public List<Guid?> Users { get; } = [];

        public async Task<T> ExecuteAsync<T>(ControlPlaneTransactionOptions options, Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken)
        {
            Users.Add(options.UserId);
            return (await work(cancellationToken)).Value;
        }
    }

    private static async Task<(AuthorizationDecision Decision, Directory Directory, Transaction Transaction)> DecideAsync(DirectoryMembership? membership, ICurrentActor? actor = null)
    {
        var directory = new Directory(membership);
        var transaction = new Transaction();
        var decision = await new WorkspaceMemberAuthorizer(directory, transaction)
            .AuthorizeAsync(new GetWorkspaceQuery(Workspace), actor ?? new Actor(ActorAudience.Business, User.ToString()), CancellationToken.None);
        return (decision, directory, transaction);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("admin")]
    [InlineData("member")]
    [InlineData("viewer")]
    public async Task An_active_member_of_an_active_workspace_is_allowed_into_exactly_that_workspace(string role)
    {
        var (decision, directory, transaction) = await DecideAsync(new DirectoryMembership(role, "active", "active"));
        Assert.True(decision.IsAllowed);
        Assert.Equal(Workspace, decision.WorkspaceId);
        Assert.False(decision.IsWorkspaceBootstrap);
        Assert.Equal([(User, Workspace)], directory.Lookups);
        Assert.Equal([User], transaction.Users); // the control-plane transaction acts for the verified subject only
    }

    [Theory]
    [InlineData(null, null, null)] // not a member, or the workspace does not exist: indistinguishable
    [InlineData("owner", "removed", null)]
    [InlineData("owner", "suspended", null)]
    [InlineData("owner", "active", "suspended")]
    [InlineData("owner", "active", "deleted")]
    public async Task Anything_else_is_a_non_disclosing_404_and_enters_no_workspace(string? role, string? membershipStatus, string? workspaceStatus)
    {
        var membership = role is null ? null : new DirectoryMembership(role, membershipStatus!, workspaceStatus);
        var (decision, _, _) = await DecideAsync(membership);
        Assert.False(decision.IsAllowed);
        Assert.Null(decision.WorkspaceId);
        Assert.Equal(ErrorCodes.NotFound, decision.Error!.Code);
    }

    [Fact]
    public async Task Another_audience_is_forbidden_without_a_lookup()
    {
        var (decision, directory, transaction) = await DecideAsync(new DirectoryMembership("owner", "active", "active"), new Actor(ActorAudience.Recipient, User.ToString()));
        Assert.Equal(ErrorCodes.Forbidden, decision.Error!.Code);
        Assert.Empty(directory.Lookups);
        Assert.Empty(transaction.Users);
    }
}
