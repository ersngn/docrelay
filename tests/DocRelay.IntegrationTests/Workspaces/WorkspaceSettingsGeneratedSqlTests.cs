using System.Net;
using System.Text.RegularExpressions;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.Workspaces.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// W02 GS-1 (standards §7; design W02.md §5.4): the statements the two writes actually send as <c>docrelay_app</c> (exact SET
/// lists of granted columns, the version predicate, no <c>RETURNING</c>), the lock scope of the settings path (the membership
/// row only, never the registry), and the fail-closed EF mapping of every column outside the grants.
/// </summary>
public sealed partial class WorkspaceSettingsGeneratedSqlTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly CommandCapture _tenant = new();
    private WorkspaceSettingsKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() =>
        _kit = await WorkspaceSettingsKit.CreateAsync(fixture, nameof(WorkspaceSettingsGeneratedSqlTests),
            afterComposition: services => services.ConfigureDbContext<WorkspacesDbContext>(o => o.AddInterceptors(_tenant)));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    [Fact]
    public async Task GS_1_the_writes_send_exact_set_lists_of_granted_columns_with_the_version_predicate_and_no_returning()
    {
        _tenant.Clear();
        using (var workspace = await _kit.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = "Generated" }, await _kit.TagAsync(_kit.Owner.Browser)))
        {
            Assert.Equal(HttpStatusCode.OK, workspace.StatusCode);
        }

        using (var settings = await _kit.PatchSettingsAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" },
                   await _kit.SettingsTagAsync(_kit.Owner.Browser)))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        var commands = _tenant.Commands.ToList();
        var registry = Assert.Single(commands, static c => c.TrimStart().StartsWith("UPDATE workspace.workspaces", StringComparison.Ordinal));
        Assert.Equal(["locale", "name", "time_zone", "updated_at", "version"], SetColumns(registry).Order(StringComparer.Ordinal));
        Assert.Matches(@"\.version = @\w+", registry);
        var settingsUpdate = Assert.Single(commands, static c => c.TrimStart().StartsWith("UPDATE workspace.settings", StringComparison.Ordinal));
        Assert.Equal(["default_access_policy", "default_reminder_policy_id", "updated_at", "version"], SetColumns(settingsUpdate).Order(StringComparer.Ordinal));
        Assert.Matches(@"\.version = @\w+", settingsUpdate);
        foreach (var write in new[] { registry, settingsUpdate })
        {
            Assert.DoesNotContain("RETURNING", write, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("now()", write, StringComparison.OrdinalIgnoreCase); // updated_at is the clock read after the locks
        }

        // The three lock statements and their order per operation (ADR-023 decision 5); the membership lock joins nothing.
        var locks = commands.Where(static c => c.Contains(" FOR ", StringComparison.Ordinal)).ToList();
        Assert.Equal(4, locks.Count);
        Assert.Contains("FROM workspace.workspaces", locks[0], StringComparison.Ordinal);
        Assert.EndsWith("FOR NO KEY UPDATE", locks[0].TrimEnd(), StringComparison.Ordinal);
        Assert.Contains("FROM workspace.memberships", locks[1], StringComparison.Ordinal);
        Assert.Contains("FROM workspace.memberships", locks[2], StringComparison.Ordinal);
        Assert.Contains("FROM workspace.settings", locks[3], StringComparison.Ordinal);
        Assert.EndsWith("FOR NO KEY UPDATE", locks[3].TrimEnd(), StringComparison.Ordinal);
        foreach (var membership in locks.Where(static l => l.Contains("workspace.memberships", StringComparison.Ordinal)))
        {
            Assert.DoesNotContain("JOIN", membership, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("workspace.workspaces", membership, StringComparison.Ordinal);
            Assert.EndsWith("FOR SHARE", membership.TrimEnd(), StringComparison.Ordinal);
        }

        Assert.DoesNotContain(commands, static c => c.Contains("DELETE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GS_1_the_settings_path_takes_no_row_lock_on_the_registry()
    {
        await using var admin = await _kit.OpenAdminAsync();
        await using var gate = await admin.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand("SELECT 1 FROM workspace.settings WHERE workspace_id = $1 FOR UPDATE", admin, gate))
        {
            hold.Parameters.Add(new NpgsqlParameter { Value = _kit.WorkspaceId });
            await hold.ExecuteNonQueryAsync(Ct);
        }

        var request = _kit.PatchSettingsAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" },
            await _kit.SettingsTagAsync(_kit.Owner.Browser));
        int pid = 0;
        for (var attempt = 0; attempt < 1200 && pid == 0; attempt++)
        {
            var pids = await Admin.ColumnAsync<int>(_kit.Db,
                "SELECT pid FROM pg_stat_activity WHERE datname = current_database() AND usename = 'docrelay_app' AND wait_event_type = 'Lock'");
            pid = pids.Count > 0 ? pids[0] : 0;
            if (pid == 0)
            {
                await Task.Delay(25, Ct);
            }
        }

        Assert.NotEqual(0, pid);
        // Waiting at the settings lock (RS-49): it already holds the membership share lock (ROW SHARE on memberships) and has
        // read the registry status without a lock (ACCESS SHARE only, never ROW SHARE on workspaces).
        var modes = await Admin.ColumnAsync<string>(_kit.Db, """
            SELECT c.relname || ':' || l.mode FROM pg_locks l JOIN pg_class c ON c.oid = l.relation
            WHERE l.pid = $1 AND c.relname IN ('workspaces', 'memberships') AND l.granted ORDER BY 1
            """, pid);
        Assert.Contains("memberships:RowShareLock", modes);
        Assert.DoesNotContain("workspaces:RowShareLock", modes);
        Assert.DoesNotContain("workspaces:RowExclusiveLock", modes);
        await gate.RollbackAsync(Ct);
        using var response = await request;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void GS_1_columns_outside_the_grants_fail_closed_on_a_tracked_update()
    {
        using var scope = _kit.Host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<DocRelay.BuildingBlocks.Application.Tenancy.WorkspaceScope>().Enter(_kit.WorkspaceId);
        var db = scope.ServiceProvider.GetRequiredService<WorkspacesDbContext>();
        string[] registryUpdatable = ["Name", "Locale", "TimeZone", "Version", "UpdatedAt"];
        string[] settingsUpdatable = ["DefaultAccessPolicy", "DefaultReminderPolicyId", "Version", "UpdatedAt"];
        foreach (var (type, updatable) in new[] { (typeof(WorkspaceRegistryRow), registryUpdatable), (typeof(SettingsRow), settingsUpdatable) })
        {
            foreach (var property in db.Model.FindEntityType(type)!.GetProperties().Where(static p => !p.IsPrimaryKey()))
            {
                var expected = updatable.Contains(property.Name) ? PropertySaveBehavior.Save : PropertySaveBehavior.Throw;
                Assert.True(expected == property.GetAfterSaveBehavior(), $"{type.Name}.{property.Name}: {property.GetAfterSaveBehavior()}");
            }
        }

        // Behaviour, not only metadata: a tracked change to a restricted column throws before any SQL is sent.
        var row = new SettingsRow { Id = Guid.CreateVersion7(), WorkspaceId = _kit.WorkspaceId, Locale = "en", DefaultAccessPolicy = "link_only" };
        db.Settings.Attach(row);
        row.Locale = "tr";
        _tenant.Clear();
        var error = Assert.Throws<InvalidOperationException>(() => db.SaveChanges());
        Assert.Contains("read-only after it has been saved", error.Message, StringComparison.Ordinal);
        Assert.Contains("Locale", error.Message, StringComparison.Ordinal);
        Assert.Empty(_tenant.Commands);
    }

    /// <summary>Code review m-4: the W02 row locks refuse to run outside the operation's tenant unit of work.</summary>
    [Fact]
    public async Task GS_1_the_lock_statements_fail_closed_outside_a_unit_of_work()
    {
        using var scope = _kit.Host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<DocRelay.BuildingBlocks.Application.Tenancy.WorkspaceScope>().Enter(_kit.WorkspaceId);
        var store = scope.ServiceProvider.GetRequiredService<DocRelay.Workspaces.Application.IWorkspaceStore>();
        _tenant.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.LockRegistryAsync(_kit.WorkspaceId, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.LockMembershipAsync(_kit.WorkspaceId, _kit.Owner.UserId, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.LockSettingsAsync(_kit.WorkspaceId, Ct));
        Assert.DoesNotContain(_tenant.Commands, static c => c.Contains(" FOR ", StringComparison.Ordinal));
    }

    private static IEnumerable<string> SetColumns(string update) =>
        SetClause().Match(update) is { Success: true } m
            ? m.Groups[1].Value.Split(',').Select(static part => part.Split('=')[0].Trim().Split('.').Last().Trim('"'))
            : throw new InvalidOperationException("No SET clause.");

    [GeneratedRegex(@"SET (.*?)\s+(?:FROM|WHERE)", RegexOptions.Singleline)]
    private static partial Regex SetClause();
}
