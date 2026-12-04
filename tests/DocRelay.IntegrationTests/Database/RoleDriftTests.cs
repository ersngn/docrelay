using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RoleDriftCollection
{
    public const string Name = "Database role drift (serial: changes cluster-wide role state)";
}

/// <summary>
/// Drift on the runtime role (memberships, role defaults, extra privileges) is detected at connect time
/// and corrected or rejected by re-running bootstrap-roles.sql. These tests mutate cluster-wide role
/// state, so they run serially after the parallel suites.
/// </summary>
[Collection(RoleDriftCollection.Name)]
public sealed class RoleDriftTests(PostgresFixture db)
{
    [Fact]
    public async Task Membership_and_role_default_drift_is_refused_then_repaired_by_bootstrap()
    {
        var grantor = $"drift_admin_{Guid.NewGuid():N}";
        await AdminAsync($"""
            CREATE ROLE {grantor} NOLOGIN;
            GRANT {DatabaseRoles.Migrator} TO {grantor} WITH ADMIN OPTION;
            GRANT {DatabaseRoles.Migrator} TO {DatabaseRoles.Runtime} GRANTED BY {grantor};
            GRANT TEMP ON DATABASE docrelay TO {DatabaseRoles.Runtime};
            GRANT USAGE ON SCHEMA public TO {DatabaseRoles.Runtime};
            ALTER ROLE {DatabaseRoles.Runtime} SET app.workspace_id = '{Guid.CreateVersion7():D}';
            """);
        try
        {
            await using (var drifted = db.CreateRuntimeServices())
            {
                await ThrowsWithMessageAsync(
                    async () => await drifted.GetRequiredService<RuntimeDataSource>().DataSource.OpenConnectionAsync(Ct),
                    "refusing to open tenant connections");
            }

            await db.RunBootstrapAsync();

            await using var connection = new NpgsqlConnection(db.AdminConnectionString);
            await connection.OpenAsync(Ct);
            await using var check = new NpgsqlCommand($"""
                SELECT (SELECT count(*) FROM pg_auth_members m WHERE m.member = '{DatabaseRoles.Runtime}'::regrole)
                     + (SELECT count(*) FROM pg_db_role_setting s WHERE s.setrole = '{DatabaseRoles.Runtime}'::regrole)
                     + CASE WHEN has_database_privilege('{DatabaseRoles.Runtime}', 'docrelay', 'TEMP') THEN 1 ELSE 0 END
                     + CASE WHEN has_schema_privilege('{DatabaseRoles.Runtime}', 'public', 'USAGE') THEN 1 ELSE 0 END
                """, connection);
            Assert.Equal(0L, await CountAsync(check));

            await using var repaired = db.CreateRuntimeServices();
            await using var opened = await repaired.GetRequiredService<RuntimeDataSource>().DataSource.OpenConnectionAsync(Ct);
            Assert.Equal(System.Data.ConnectionState.Open, opened.State);
        }
        finally
        {
            // Each statement separately: earlier ones may already be undone by bootstrap.
            await AdminAsync($"REVOKE {DatabaseRoles.Migrator} FROM {DatabaseRoles.Runtime} GRANTED BY {grantor} CASCADE;", ignoreErrors: true);
            await AdminAsync($"ALTER ROLE {DatabaseRoles.Runtime} RESET ALL;", ignoreErrors: true);
            await AdminAsync($"REVOKE {DatabaseRoles.Migrator} FROM {grantor} CASCADE;", ignoreErrors: true);
            await AdminAsync($"DROP ROLE IF EXISTS {grantor};", ignoreErrors: true);
            await db.RunBootstrapAsync();
        }
    }

    [Fact]
    public async Task Default_privileges_for_the_runtime_role_make_bootstrap_fail_closed()
    {
        await AdminAsync($"ALTER DEFAULT PRIVILEGES FOR ROLE {DatabaseRoles.Migrator} IN SCHEMA {ProbeSchema.Schema} GRANT SELECT ON TABLES TO {DatabaseRoles.Runtime};");
        try
        {
            var error = await ThrowsPostgresAsync(() => db.RunBootstrapAsync());
            Assert.Contains("Default privileges grant to docrelay_app", error.MessageText, StringComparison.Ordinal);
        }
        finally
        {
            await AdminAsync($"ALTER DEFAULT PRIVILEGES FOR ROLE {DatabaseRoles.Migrator} IN SCHEMA {ProbeSchema.Schema} REVOKE SELECT ON TABLES FROM {DatabaseRoles.Runtime};");
        }

        await db.RunBootstrapAsync(); // clean again
    }

    [Fact]
    public async Task Objects_owned_by_the_runtime_role_make_bootstrap_fail_closed()
    {
        var schema = $"drift_owned_{Guid.NewGuid():N}";
        await AdminAsync($"CREATE SCHEMA {schema}; CREATE TABLE {schema}.owned (id uuid); ALTER TABLE {schema}.owned OWNER TO {DatabaseRoles.Runtime};");
        try
        {
            var error = await ThrowsPostgresAsync(() => db.RunBootstrapAsync());
            Assert.Contains("docrelay_app owns schemas or relations", error.MessageText, StringComparison.Ordinal);
        }
        finally
        {
            await AdminAsync($"DROP SCHEMA {schema} CASCADE;");
        }

        await db.RunBootstrapAsync(); // clean again
    }

    /// <summary>
    /// P1-C (T-5): the role check runs for every new physical connection of a data source; a result is never
    /// remembered. Serial here because it gives a role a session default for a moment.
    /// </summary>
    [Theory]
    [InlineData("runtime")]
    [InlineData("control")]
    [InlineData("scheduler")]
    public Task A_role_default_set_after_the_first_open_is_refused_on_the_next_physical_connection(string name) =>
        RoleVerificationTests.AssertEveryPhysicalConnectionIsVerifiedAsync(db, RoleVerificationTests.Named(name));

    private async Task AdminAsync(string sql, bool ignoreErrors = false)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only DDL with generated identifiers
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        try
        {
            await command.ExecuteNonQueryAsync(Ct);
        }
        catch (PostgresException) when (ignoreErrors)
        {
            // best-effort cleanup
        }
    }

    /// <summary>F04 review L5: a role that is a member of a restricted role is detected and repaired.</summary>
    [Fact]
    public async Task Reverse_membership_of_restricted_roles_is_refused_then_repaired_by_bootstrap()
    {
        var holder = $"drift_holder_{Guid.NewGuid():N}";
        await AdminAsync($"CREATE ROLE {holder} NOLOGIN; GRANT {DatabaseRoles.Scheduler} TO {holder}; GRANT {DatabaseRoles.Runtime} TO {holder};");
        try
        {
            await using (var scheduler = BuildingBlocks.Infrastructure.Jobs.SchedulerDataSource.Create(db.SchedulerConnectionString))
            {
                await ThrowsWithMessageAsync(async () => await scheduler.DataSource.OpenConnectionAsync(Ct), "refusing to open scheduler connections");
            }

            await using (var runtime = db.CreateRuntimeServices())
            {
                await ThrowsWithMessageAsync(
                    async () => await runtime.GetRequiredService<RuntimeDataSource>().DataSource.OpenConnectionAsync(Ct), "refusing to open tenant connections");
            }

            await db.RunBootstrapAsync();

            await using var connection = new NpgsqlConnection(db.AdminConnectionString);
            await connection.OpenAsync(Ct);
            await using var check = new NpgsqlCommand($"""
                SELECT count(*) FROM pg_auth_members m
                WHERE m.roleid IN ('{DatabaseRoles.Scheduler}'::regrole, '{DatabaseRoles.Runtime}'::regrole)
                """, connection);
            Assert.Equal(0L, await CountAsync(check));
        }
        finally
        {
            await AdminAsync($"DROP ROLE IF EXISTS {holder};");
        }
    }
}
