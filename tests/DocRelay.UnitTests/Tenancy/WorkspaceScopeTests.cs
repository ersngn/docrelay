using DocRelay.BuildingBlocks.Application.Tenancy;

namespace DocRelay.UnitTests.Tenancy;

public sealed class WorkspaceScopeTests
{
    private static readonly Guid WorkspaceA = Guid.Parse("0193f000-0000-7000-8000-00000000000a");
    private static readonly Guid WorkspaceB = Guid.Parse("0193f000-0000-7000-8000-00000000000b");

    [Fact]
    public void New_scope_has_no_workspace()
    {
        var scope = new WorkspaceScope();

        Assert.Null(scope.WorkspaceId);
        Assert.False(scope.HasWorkspace);
    }

    [Fact]
    public void Enter_sets_the_verified_workspace()
    {
        var scope = new WorkspaceScope();

        scope.Enter(WorkspaceA);

        Assert.Equal(WorkspaceA, scope.WorkspaceId);
        Assert.True(scope.HasWorkspace);
    }

    [Fact]
    public void Empty_workspace_id_is_rejected()
    {
        var scope = new WorkspaceScope();

        Assert.Throws<ArgumentException>(() => scope.Enter(Guid.Empty));
        Assert.Null(scope.WorkspaceId);
    }

    [Fact]
    public void Re_entering_the_same_workspace_is_idempotent()
    {
        var scope = new WorkspaceScope();
        scope.Enter(WorkspaceA);

        scope.Enter(WorkspaceA);

        Assert.Equal(WorkspaceA, scope.WorkspaceId);
    }

    [Fact]
    public void Switching_workspace_within_one_scope_is_rejected()
    {
        var scope = new WorkspaceScope();
        scope.Enter(WorkspaceA);

        Assert.Throws<InvalidOperationException>(() => scope.Enter(WorkspaceB));
        Assert.Equal(WorkspaceA, scope.WorkspaceId);
    }
}
