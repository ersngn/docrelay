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
                    await Admin.ExecAsync(owner.Db, "UPDATE workspace.memberships SET status = 'removed' WHERE workspace_id = $1 AND user_id = $2", workspaceId, userId);
                    owner.Fired = true;
                }

                return found;
            }

            public Task<IReadOnlyList<DirectoryEntry>> ListAsync(Guid userId, Guid? afterId, int take, CancellationToken cancellationToken) =>
                inner.ListAsync(userId, afterId, take, cancellationToken);
        }
    }
}
