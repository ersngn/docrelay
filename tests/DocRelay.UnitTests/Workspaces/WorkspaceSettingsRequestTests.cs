using DocRelay.BuildingBlocks.Application.Concurrency;
using DocRelay.Workspaces.Application;
using DocRelay.Workspaces.Application.Workspaces;

namespace DocRelay.UnitTests.Workspaces;

/// <summary>W02 request redaction (standards §13) and the workspace tag material (ADR-023 decision 6).</summary>
public sealed class WorkspaceSettingsRequestTests
{
    [Fact]
    public void Commands_and_inputs_never_render_their_values()
    {
        var precondition = new Precondition("\"v1.AAAAAAAAAAAAAAAAAAAAAAAA\"");
        var texts = new object[]
        {
            new UpdateWorkspaceCommand(Guid.CreateVersion7(), precondition, new WorkspacePatchInput("Secret Studio Name", "tr", "Europe/Istanbul")),
            new WorkspacePatchInput("Secret Studio Name", "tr", "Europe/Istanbul"),
            new UpdateWorkspaceSettingsCommand(Guid.CreateVersion7(), precondition, new SettingsPatchInput("email_otp", true, null)),
            new SettingsPatchInput("email_otp", true, null),
        }.Select(static o => o.ToString()!).ToList();
        Assert.All(texts, static t => Assert.DoesNotContain("Secret Studio Name", t, StringComparison.Ordinal));
        Assert.All(texts, static t => Assert.DoesNotContain("Europe/Istanbul", t, StringComparison.Ordinal));
        Assert.All(texts, static t => Assert.DoesNotContain("email_otp", t, StringComparison.Ordinal));
    }

    [Fact]
    public void The_workspace_tag_binds_the_registry_version_and_the_membership_id_and_version()
    {
        var workspace = Guid.CreateVersion7();
        var owner = Guid.CreateVersion7();
        var admin = Guid.CreateVersion7();
        var tag = WorkspaceTags.ForWorkspace(workspace, 1, owner, 1);
        Assert.Matches("^\"v1\\.[A-Za-z0-9_-]{24}\"$", tag);
        Assert.Equal(tag, WorkspaceTags.ForWorkspace(workspace, 1, owner, 1)); // deterministic
        Assert.NotEqual(tag, WorkspaceTags.ForWorkspace(workspace, 1, admin, 1)); // two members at equal versions (OD-W02-6)
        Assert.NotEqual(tag, WorkspaceTags.ForWorkspace(workspace, 2, owner, 1));
        Assert.NotEqual(tag, WorkspaceTags.ForWorkspace(workspace, 1, owner, 2));
        var details = new WorkspaceDetails(workspace, "N", "active", "owner", "active", "tr", "Etc/UTC", "TR", "TRY", 1, owner, 1);
        Assert.Equal(tag, WorkspaceTags.For(details));
        var settings = new SettingsDetails(Guid.CreateVersion7(), workspace, "link_only", null, null, 1);
        Assert.NotEqual(WorkspaceTags.For(settings), WorkspaceTags.For(settings with { Version = 2 }));
    }
}
