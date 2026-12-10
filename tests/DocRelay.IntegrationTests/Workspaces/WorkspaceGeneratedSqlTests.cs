using System.Net;
using System.Text.RegularExpressions;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.Workspaces.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Workspaces.WorkspaceTestKit;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// The SQL that W01's contexts actually send (backend standards §7; design J2), captured while the real flows run as
/// <c>docrelay_control</c> and <c>docrelay_app</c>: every write stays inside the role's column grant, reservation updates
/// are filtered by user and state (phase C also by the lease token) and never use RETURNING, the registry insert names only
/// the creation columns (ADR-015 A9 R6), and no W01 statement deletes anything.
/// </summary>
public sealed partial class WorkspaceGeneratedSqlTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly string[] ReservationUpdateColumns = ["status", "status_code", "lease_token", "lease_until", "completed_at"];
    private static readonly string[] RegistryInsertColumns = ["id", "name", "slug", "status", "locale", "time_zone", "billing_country", "currency", "region_code"];

    private WorkspaceTestKit _kit = null!;
    private readonly CommandCapture _control = new();
    private readonly CommandCapture _tenant = new();

    public async ValueTask InitializeAsync() => _kit = await WorkspaceTestKit.CreateAsync(fixture, nameof(WorkspaceGeneratedSqlTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private void Capture(IServiceCollection services)
    {
        services.ConfigureDbContext<WorkspaceControlDbContext>(o => o.AddInterceptors(_control));
        services.ConfigureDbContext<WorkspacesDbContext>(o => o.AddInterceptors(_tenant));
    }

    [Fact]
    public async Task J2_reservation_and_creation_statements_stay_within_the_grants()
    {
        var host = await _kit.StartAsync(afterComposition: Capture);
        var owner = await _kit.SignedInUserAsync(host);

        // Create (phase A insert, phase B, phase C), a lost phase C repaired by phase A, and a takeover.
        var key = NewKey();
        using (var created = await CreateAsync(owner.Browser, key))
        {
            await CreatedIdAsync(created);
        }

        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.creation_requests SET status = 'pending', status_code = NULL, completed_at = NULL, lease_token = gen_random_uuid(), lease_until = now() WHERE user_id = $1", owner.UserId);
        using (var repaired = await CreateAsync(owner.Browser, key))
        {
            Assert.Equal(HttpStatusCode.Created, repaired.StatusCode);
        }

        var takeover = NewKey();
        await WorkspaceFixtures.SeedReservationAsync(_kit.Db, owner.UserId, takeover, Guid.CreateVersion7(), "pending");
        await Admin.ExecAsync(_kit.Db, """
            UPDATE workspace.creation_requests SET lease_until = now() - interval '1 second',
                request_hash = (SELECT request_hash FROM workspace.creation_requests WHERE idempotency_key = $2)
            WHERE idempotency_key = $1
            """, takeover, key);
        using (var taken = await CreateAsync(owner.Browser, takeover))
        {
            Assert.Equal(HttpStatusCode.Created, taken.StatusCode);
        }

        var control = _control.Commands.Where(static c => c.Contains("creation_requests", StringComparison.Ordinal)).ToList();
        var updates = control.Where(static c => c.TrimStart().StartsWith("UPDATE", StringComparison.Ordinal)).ToList();
        Assert.True(updates.Count >= 3, $"phase C, repair and takeover updates expected; got {updates.Count}");
        foreach (var update in updates)
        {
            Assert.DoesNotContain("RETURNING", update, StringComparison.OrdinalIgnoreCase);
            Assert.All(SetColumns(update), c => Assert.Contains(c, ReservationUpdateColumns));
            Assert.Contains("user_id = ", update, StringComparison.Ordinal);
            Assert.Contains("status = 'pending'", update, StringComparison.Ordinal);
        }

        // Phase C: the completion columns, fenced by the lease token; the repair (phase A, under the row lock) has no token.
        // completed_at is a parameter: the database clock read after the row lock (RS-35), never now() (the transaction start).
        Assert.Contains(updates, static u => u.Contains("c.lease_token = @token", StringComparison.Ordinal) && System.Text.RegularExpressions.Regex.IsMatch(u, @"completed_at = @\w+,"));
        Assert.Contains(updates, static u => !u.Contains("c.lease_token = @", StringComparison.Ordinal) && System.Text.RegularExpressions.Regex.IsMatch(u, @"completed_at = @\w+,"));
        Assert.DoesNotContain(updates, static u => u.Contains("now()", StringComparison.OrdinalIgnoreCase));
        Assert.True(control.Count(static c => c.Contains("FOR UPDATE", StringComparison.Ordinal)) >= 4,
            "phase A (create, repair, takeover) and phase C each lock the reservation row before reading the clock");
        Assert.Contains(control, static c => c.Contains("FOR UPDATE", StringComparison.Ordinal));
        Assert.Contains(control, static c => c.Contains("ON CONFLICT (user_id, idempotency_key) DO NOTHING", StringComparison.Ordinal));
        Assert.DoesNotContain(_control.Commands, static c => c.Contains("DELETE", StringComparison.OrdinalIgnoreCase));

        // The control plane reads only directory columns of the registry and memberships.
        foreach (var read in _control.Commands.Where(static c => c.Contains("workspace.workspaces", StringComparison.Ordinal) || c.Contains("workspace.memberships", StringComparison.Ordinal)))
        {
            Assert.DoesNotContain("billing_country", read, StringComparison.Ordinal);
            Assert.DoesNotContain("can_download", read, StringComparison.Ordinal);
            Assert.DoesNotContain("time_zone", read, StringComparison.Ordinal);
        }

        var registryInsert = Assert.Single(_tenant.Commands.Where(static c => c.Contains("INSERT INTO workspace.workspaces", StringComparison.Ordinal)).Distinct());
        var registryColumns = InsertColumns(registryInsert);
        Assert.All(registryColumns, c => Assert.Contains(c, RegistryInsertColumns)); // within the column grant (status takes its default)
        Assert.Equal(["billing_country", "currency", "id", "locale", "name", "region_code", "slug", "time_zone"], registryColumns.Order());
        Assert.DoesNotContain(_tenant.Commands, static c => c.Contains("DELETE", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(_tenant.Commands, static c => c.TrimStart().StartsWith("UPDATE workspace.", StringComparison.Ordinal));
        foreach (var insert in _tenant.Commands.Where(static c => c.Contains("INSERT INTO workspace.memberships", StringComparison.Ordinal) || c.Contains("INSERT INTO workspace.settings", StringComparison.Ordinal)))
        {
            Assert.DoesNotContain("version", InsertColumns(insert));
            Assert.DoesNotContain("created_at", InsertColumns(insert));
        }
    }

    private static IEnumerable<string> SetColumns(string update) =>
        SetClause().Match(update) is { Success: true } m
            ? m.Groups[1].Value.Split(',').Select(static part => part.Split('=')[0].Trim().Split('.').Last().Trim('"'))
            : throw new InvalidOperationException("No SET clause.");

    private static string[] InsertColumns(string insert) =>
        InsertClause().Match(insert) is { Success: true } m
            ? m.Groups[1].Value.Split(',').Select(static c => c.Trim().Trim('"')).ToArray()
            : throw new InvalidOperationException("No column list.");

    [GeneratedRegex(@"SET (.*?)\s+(?:FROM|WHERE)", RegexOptions.Singleline)]
    private static partial Regex SetClause();

    [GeneratedRegex(@"INSERT INTO workspace\.\w+ \(([^)]*)\)", RegexOptions.Singleline)]
    private static partial Regex InsertClause();
}
