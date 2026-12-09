using System.Net;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.Workspaces.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DocRelay.IntegrationTests.Workspaces.WorkspaceTestKit;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// Membership changes that land between two reads (design §12.3 A2 and D1): the current membership always decides, never an
/// earlier page or an earlier authorization. The changes are real database updates made by the administrator at the exact
/// point under test.
/// </summary>
public sealed class WorkspaceDirectoryConsistencyTests(PostgresFixture fixture) : IAsyncLifetime
{
    private WorkspaceTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await WorkspaceTestKit.CreateAsync(fixture, nameof(WorkspaceDirectoryConsistencyTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    /// <summary>A2: a membership removed after page 1 was served is absent from page 2 (the cursor carries no authority).</summary>
    [Fact]
    public async Task A2_a_membership_removed_between_directory_pages_is_absent_from_the_next_page()
    {
        var host = await _kit.StartAsync();
        var a = await _kit.SignedInUserAsync(host);
        var created = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            using var response = await CreateAsync(a.Browser, NewKey(), Body(name: $"Workspace {i}"));
            created.Add(await CreatedIdAsync(response));
        }

        using var first = await a.Browser.SendAsync(HttpMethod.Get, "/workspaces?limit=2", null);
        var page1 = await JsonAsync(first);
        Assert.Equal(created[..2], page1.GetProperty("items").EnumerateArray().Select(static e => e.GetProperty("id").GetGuid()));
        var cursor = page1.GetProperty("nextCursor").GetString()!;

        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.memberships SET status = 'removed' WHERE workspace_id = $1 AND user_id = $2", created[2], a.UserId);

        using var second = await a.Browser.SendAsync(HttpMethod.Get, $"/workspaces?limit=2&cursor={Uri.EscapeDataString(cursor)}", null);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal([created[3]], (await JsonAsync(second)).GetProperty("items").EnumerateArray().Select(static e => e.GetProperty("id").GetGuid()));
    }

    /// <summary>
    /// D1: the membership is removed after the authorizer admitted the request and before the handler reads the workspace in
    /// its scope. The handler's in-scope re-check answers the same non-disclosing 404 as for a non-member.
    /// </summary>
    [Fact]
    public async Task D1_a_membership_removed_between_the_authorizer_and_the_handler_is_404()
    {
        var removal = new RemovalAfterAuthorization(_kit.Db);
        var host = await _kit.StartAsync(afterComposition: removal.Install);
        var a = await _kit.SignedInUserAsync(host);
        using var created = await CreateAsync(a.Browser, NewKey());
        var id = await CreatedIdAsync(created);

        using (var before = await a.Browser.SendAsync(HttpMethod.Get, $"/workspaces/{id}", null))
        {
            Assert.Equal(HttpStatusCode.OK, before.StatusCode); // positive control: unarmed, the member reads it
        }

        removal.Arm(id, a.UserId);
        using var raced = await a.Browser.SendAsync(HttpMethod.Get, $"/workspaces/{id}", null);
        Assert.True(removal.Fired, "the membership was not removed between the authorizer and the handler");
        Assert.Equal(HttpStatusCode.NotFound, raced.StatusCode);
        Assert.Equal("NOT_FOUND", await CodeAsync(raced));
        Assert.False(raced.Headers.Contains("ETag"));
    }

    /// <summary>Removes the membership right after the directory lookup the authorizer makes, once, when armed.</summary>
    private sealed class RemovalAfterAuthorization(IsolatedDatabase db)
    {
        private readonly IsolatedDatabase _db = db;
        private (Guid Workspace, Guid User)? _armed;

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
                    await Admin.ExecAsync(owner._db, "UPDATE workspace.memberships SET status = 'removed' WHERE workspace_id = $1 AND user_id = $2", workspaceId, userId);
                    owner.Fired = true;
                }

                return found;
            }

            public Task<IReadOnlyList<DirectoryEntry>> ListAsync(Guid userId, Guid? afterId, int take, CancellationToken cancellationToken) =>
                inner.ListAsync(userId, afterId, take, cancellationToken);
        }
    }
}
