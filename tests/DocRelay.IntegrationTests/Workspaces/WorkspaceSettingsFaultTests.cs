using System.Net;
using DocRelay.Audit.Contracts;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.Workspaces.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DocRelay.IntegrationTests.Workspaces.WorkspaceSettingsKit;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// W02-T01 fault rows (design W02.md §8): FI-1 (a failure after the UPDATE rolls back the write and its audit intent) and RD-1
/// (a membership removed between the authorizer and the settings read is the same 404, without a tag). Each test arms a
/// decorator installed in its own host; synthetic data only.
/// </summary>
public sealed class WorkspaceSettingsFaultTests(PostgresFixture fixture)
{
    [Fact]
    public async Task FI_1_a_failure_after_the_update_rolls_back_the_row_and_the_audit_intent()
    {
        var outbox = new FailingAudit();
        await using var kit = await WorkspaceSettingsKit.CreateAsync(fixture, nameof(FI_1_a_failure_after_the_update_rolls_back_the_row_and_the_audit_intent),
            afterComposition: outbox.Install);
        var tag = await kit.TagAsync(kit.Owner.Browser);
        var settingsTag = await kit.SettingsTagAsync(kit.Owner.Browser);
        var before = await kit.StateAsync();
        outbox.Armed = true;

        using (var workspace = await kit.PatchAsync(kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = "Never stored" }, tag))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, workspace.StatusCode);
        }

        using (var settings = await kit.PatchSettingsAsync(kit.Owner.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" }, settingsTag))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, settings.StatusCode);
        }

        Assert.Equal(2, outbox.Failures); // both reached the audit step after their UPDATE
        Assert.Equal(before, await kit.StateAsync());
        outbox.Armed = false;
        using var retry = await kit.PatchAsync(kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = "Stored" }, tag);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode); // the tag is still current: nothing had changed
    }

    [Fact]
    public async Task RD_1_a_membership_removed_between_the_authorizer_and_the_settings_read_is_404_without_a_tag()
    {
        var removal = new RemovalAfterAuthorization();
        await using var kit = await WorkspaceSettingsKit.CreateAsync(fixture, nameof(RD_1_a_membership_removed_between_the_authorizer_and_the_settings_read_is_404_without_a_tag),
            afterComposition: removal.Install);
        removal.Db = kit.Db;
        using (var before = await kit.GetSettingsAsync(kit.Owner.Browser))
        {
            Assert.Equal(HttpStatusCode.OK, before.StatusCode); // positive control: unarmed, the owner reads them
        }

        removal.Arm(kit.WorkspaceId, kit.Owner.UserId);
        using var raced = await kit.GetSettingsAsync(kit.Owner.Browser);
        Assert.True(removal.Fired, "the membership was not removed between the authorizer and the handler");
        Assert.Equal((HttpStatusCode.NotFound, "NOT_FOUND"), (raced.StatusCode, await CodeAsync(raced)));
        Assert.False(raced.Headers.Contains("ETag"));
    }

    /// <summary>
    /// The workspace becomes non-active between the authorizer and the handler (code review m-2): the in-transaction re-check
    /// on the locked or read registry status answers the same 404 for both PATCHes, and nothing is written.
    /// </summary>
    [Fact]
    public async Task RD_1_a_workspace_suspended_between_the_authorizer_and_the_write_is_404_and_nothing_is_written()
    {
        var removal = new RemovalAfterAuthorization { Change = "UPDATE workspace.workspaces SET status = 'suspended' WHERE id = $1 AND $2 IS NOT NULL" };
        await using var kit = await WorkspaceSettingsKit.CreateAsync(fixture, nameof(RD_1_a_workspace_suspended_between_the_authorizer_and_the_write_is_404_and_nothing_is_written),
            afterComposition: removal.Install);
        removal.Db = kit.Db;
        var tag = await kit.TagAsync(kit.Owner.Browser);
        var settingsTag = await kit.SettingsTagAsync(kit.Owner.Browser);
        foreach (var settings in new[] { false, true })
        {
            await Admin.ExecAsync(kit.Db, "UPDATE workspace.workspaces SET status = 'active' WHERE id = $1", kit.WorkspaceId);
            var before = await kit.StateAsync();
            removal.Arm(kit.WorkspaceId, kit.Owner.UserId);
            using var raced = settings
                ? await kit.PatchSettingsAsync(kit.Owner.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" }, settingsTag)
                : await kit.PatchAsync(kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = "Never stored" }, tag);
            Assert.True(removal.Fired);
            Assert.Equal((HttpStatusCode.NotFound, "NOT_FOUND"), (raced.StatusCode, await CodeAsync(raced)));
            var after = await kit.StateAsync();
            Assert.Equal((before["settings"], before["outbox"], before["memberships"]), (after["settings"], after["outbox"], after["memberships"]));
            Assert.Equal(1L, await Admin.ScalarAsync<long>(kit.Db, "SELECT version FROM workspace.workspaces WHERE id = $1", kit.WorkspaceId));
        }
    }

    /// <summary>Throws instead of enqueuing a W02 audit intent while armed (after the handler's UPDATE ran).</summary>
    private sealed class FailingAudit
    {
        public bool Armed { get; set; }

        public int Failures { get; private set; }

        public void Install(IServiceCollection services)
        {
            var original = services.Last(static d => d.ServiceType == typeof(IOutbox));
            services.Replace(ServiceDescriptor.Scoped<IOutbox>(sp => new Decorator(
                original.ImplementationFactory is { } factory ? (IOutbox)factory(sp) : (IOutbox)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), this)));
        }

        private sealed class Decorator(IOutbox inner, FailingAudit owner) : IOutbox
        {
            public Task<Guid> EnqueueAsync<TEvent>(TEvent payload, IntegrationEventMetadata metadata, CancellationToken cancellationToken)
                where TEvent : class
            {
                if (owner.Armed && payload is AuditRequested { Action: "workspace.updated" or "workspace.settings_updated" })
                {
                    owner.Failures++;
                    throw new InvalidOperationException("Injected fault after the W02 update (FI-1).");
                }

                return inner.EnqueueAsync(payload, metadata, cancellationToken);
            }
        }
    }

    /// <summary>Removes the membership right after the authorizer's directory lookup, once, when armed (the W01 D1 technique).</summary>
    private sealed class RemovalAfterAuthorization
    {
        private (Guid Workspace, Guid User)? _armed;

        public IsolatedDatabase Db { get; set; } = null!;

        /// <summary>The change made after the lookup ($1 workspace, $2 user); by default the membership is removed.</summary>
        public string Change { get; init; } = "UPDATE workspace.memberships SET status = 'removed' WHERE workspace_id = $1 AND user_id = $2";

        public bool Fired { get; private set; }

        public void Arm(Guid workspace, Guid user) => _armed = (workspace, user);

        public void Install(IServiceCollection services)
        {
            var original = services.Single(static d => d.ServiceType == typeof(IMembershipDirectory));
            services.Replace(ServiceDescriptor.Scoped<IMembershipDirectory>(sp =>
                new Directory((IMembershipDirectory)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), this)));
        }

        private sealed class Directory(IMembershipDirectory inner, RemovalAfterAuthorization owner) : IMembershipDirectory
        {
            public async Task<DirectoryMembership?> FindAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken)
            {
                var found = await inner.FindAsync(userId, workspaceId, cancellationToken);
                if (owner._armed is { } armed && armed == (workspaceId, userId))
                {
                    owner._armed = null;
                    await Admin.ExecAsync(owner.Db, owner.Change, workspaceId, userId);
                    owner.Fired = true;
                }

                return found;
            }

            public Task<IReadOnlyList<DirectoryEntry>> ListAsync(Guid userId, Guid? afterId, int take, CancellationToken cancellationToken) =>
                inner.ListAsync(userId, afterId, take, cancellationToken);
        }
    }
}
