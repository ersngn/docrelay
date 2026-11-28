using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Migrator;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>F02 criterion 1: RLS is mandatory for the runtime role (F02-T01 role separation).</summary>
public sealed class DatabaseRoleTests(PostgresFixture db)
{
    [Fact]
    public async Task Runtime_role_has_no_privileged_attributes_or_memberships()
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("""
            SELECT rolsuper, rolbypassrls, rolcreaterole, rolcreatedb, rolreplication, rolinherit,
                   (SELECT count(*) FROM pg_auth_members m WHERE m.member = r.oid)
            FROM pg_roles r WHERE rolname = $1
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Runtime });
        await using var reader = await command.ExecuteReaderAsync(Ct);

        Assert.True(await reader.ReadAsync(Ct));
        Assert.False(reader.GetBoolean(0), "SUPERUSER");
        Assert.False(reader.GetBoolean(1), "BYPASSRLS");
        Assert.False(reader.GetBoolean(2), "CREATEROLE");
        Assert.False(reader.GetBoolean(3), "CREATEDB");
        Assert.False(reader.GetBoolean(4), "REPLICATION");
        Assert.False(reader.GetBoolean(5), "INHERIT");
        Assert.Equal(0L, reader.GetInt64(6));
    }

    [Fact]
    public async Task Runtime_role_owns_no_schema_or_relation()
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM pg_namespace WHERE nspowner = r.oid)
                 + (SELECT count(*) FROM pg_class WHERE relowner = r.oid)
            FROM pg_roles r WHERE rolname = $1
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Runtime });

        Assert.Equal(0L, await CountAsync(command));
    }

    [Theory]
    [InlineData("CREATE TABLE tenancy_probe.intruder (id int)")]
    [InlineData("CREATE SCHEMA intruder")]
    [InlineData("ALTER TABLE tenancy_probe.parents DISABLE ROW LEVEL SECURITY")]
    [InlineData("ALTER TABLE tenancy_probe.parents NO FORCE ROW LEVEL SECURITY")]
    [InlineData("DROP POLICY tenant_scope ON tenancy_probe.parents")]
    [InlineData("TRUNCATE tenancy_probe.parents")]
    [InlineData("CREATE TEMP TABLE scratch (id int)")]
    public async Task Runtime_role_cannot_run_ddl_or_weaken_rls(string ddl)
    {
        await using var connection = new NpgsqlConnection(db.RuntimeConnectionString);
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only constant statements
        await using var command = new NpgsqlCommand(ddl, connection);
#pragma warning restore CA2100

        var error = await ThrowsPostgresAsync(() => command.ExecuteNonQueryAsync(Ct));

        Assert.Contains(error.SqlState, new[] { PostgresErrorCodes.InsufficientPrivilege, "42501" });
    }

    [Fact]
    public async Task Runtime_data_source_refuses_superuser_credentials()
    {
        await using var source = RuntimeDataSource.Create(db.AdminConnectionString);

        await ThrowsWithMessageAsync(async () => await source.DataSource.OpenConnectionAsync(Ct), "non-owner role without SUPERUSER or BYPASSRLS");
    }

    [Fact]
    public async Task Runtime_data_source_refuses_the_owning_migrator_credentials()
    {
        await using var source = RuntimeDataSource.Create(db.MigratorConnectionString);

        await ThrowsWithMessageAsync(async () => await source.DataSource.OpenConnectionAsync(Ct), "non-owner role without SUPERUSER or BYPASSRLS");
    }

    [Fact]
    public async Task Runtime_data_source_refuses_a_bypassrls_role()
    {
        var secret = PostgresFixture.RandomSecret();
        var roleName = $"probe_bypass_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        {
            await admin.OpenAsync(Ct);
#pragma warning disable CA2100 // generated identifier and random hex secret
            await using var create = new NpgsqlCommand(
                $"CREATE ROLE {roleName} LOGIN BYPASSRLS PASSWORD '{secret}'; GRANT CONNECT ON DATABASE docrelay TO {roleName};", admin);
#pragma warning restore CA2100
            await create.ExecuteNonQueryAsync(Ct);
        }

        await using var source = RuntimeDataSource.Create(db.WithCredentials(roleName, secret));

        await ThrowsWithMessageAsync(async () => await source.DataSource.OpenConnectionAsync(Ct), "non-owner role without SUPERUSER or BYPASSRLS");
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("runtime")]
    public async Task Migrator_refuses_superuser_and_runtime_credentials(string who)
    {
        var connectionString = who == "admin" ? db.AdminConnectionString : db.RuntimeConnectionString;

        await ThrowsWithMessageAsync(
            () => MigrationRunner.VerifyMigratorRoleAsync(connectionString, Ct), "dedicated DDL role");
    }
}
