using DocRelay.Migrator;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// MG-1 (I04 design §8): <c>IdentityMfa</c> upgrades a database holding I01/I02 data (a confirmed account, a live business
/// session): the data survives unchanged. Its precondition refuses an account that claims MFA without an authenticator,
/// and the refused migration leaves the schema as it was (development rollback only; production never runs Down).
/// </summary>
[Collection(RoleDriftCollection.Name)]
public sealed class IdentityMfaMigrationUpgradeTests(PostgresFixture db)
{
    private const string Previous = "20261208133838_BusinessSessions";

    [Fact]
    public async Task MG_1_identity_mfa_upgrades_existing_accounts_and_sessions_and_refuses_a_false_mfa_claim()
    {
        var database = $"docrelay_mfaup_{Guid.NewGuid():N}"[..30];
        await ExecAsync(null, $"CREATE DATABASE {database}");
        try
        {
            await db.RunBootstrapAsync(database: database);
            var migrator = PostgresFixture.ForDatabase(db.MigratorConnectionString, database);
            await MigrationRunner.MigrateAllAsync(migrator, NullLogger.Instance, Ct);
            await using (var identity = Identity(migrator))
            {
                await identity.GetService<IMigrator>().MigrateAsync(Previous, cancellationToken: Ct);
            }

            Assert.Equal(0L, await CountAsync(database, "SELECT count(*) FROM pg_class WHERE oid = to_regclass('identity.mfa_authenticators')"));
            var user = Guid.CreateVersion7();
            var session = Guid.CreateVersion7();
            await ExecAsync(database, $"""
                INSERT INTO identity.users (id, user_name, normalized_user_name, email, normalized_email, email_confirmed, password_hash,
                                            display_name, security_stamp, concurrency_stamp, phone_number_confirmed, two_factor_enabled,
                                            lockout_enabled, access_failed_count, locale, time_zone)
                VALUES ('{user}', 'mg1@example.test', 'MG1@EXAMPLE.TEST', 'mg1@example.test', 'MG1@EXAMPLE.TEST', true, 'synthetic-not-a-hash',
                        'MG-1', 's0', 'c0', false, true, true, 0, 'en', 'UTC');
                INSERT INTO identity.sessions (id, user_id, audience, secret_hash, security_stamp_hash, persistent, last_seen_at, expires_at)
                VALUES ('{session}', '{user}', 'business', sha256('mg1-session'::bytea), sha256('s0'::bytea), false, clock_timestamp(),
                        clock_timestamp() + interval '8 hours');
                """);
            var before = await NamesAsync(database, $"SELECT row_to_json(s)::text FROM identity.sessions s WHERE id = '{session}'");

            // An account claiming MFA without an authenticator: the precondition aborts the migration, nothing is created.
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => MigrationRunner.MigrateAllAsync(migrator, NullLogger.Instance, Ct));
            Assert.Contains("two_factor_enabled without an MFA authenticator", refused.ToString(), StringComparison.Ordinal);
            Assert.Equal(0L, await CountAsync(database, "SELECT count(*) FROM pg_class WHERE oid = to_regclass('identity.mfa_authenticators')"));
            await using (var identity = Identity(migrator))
            {
                Assert.Equal(Previous, (await identity.Database.GetAppliedMigrationsAsync(Ct)).Last());
            }

            // The consistent I01/I02 state upgrades; the account and its session are unchanged.
            await ExecAsync(database, $"UPDATE identity.users SET two_factor_enabled = false WHERE id = '{user}'");
            await MigrationRunner.MigrateAllAsync(migrator, NullLogger.Instance, Ct);
            await using (var identity = Identity(migrator))
            {
                Assert.Empty(await identity.Database.GetPendingMigrationsAsync(Ct));
            }

            Assert.Equal(before, await NamesAsync(database, $"SELECT row_to_json(s)::text FROM identity.sessions s WHERE id = '{session}'"));
            Assert.Equal(1L, await CountAsync(database, $"SELECT count(*) FROM identity.users WHERE id = '{user}' AND email_confirmed AND NOT two_factor_enabled"));
            Assert.Equal(0L, await CountAsync(database, "SELECT count(*) FROM identity.mfa_authenticators"));

            await using var admin = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database));
            await admin.OpenAsync(Ct);
            await using var transaction = await admin.BeginTransactionAsync(Ct);
            var violations = await CatalogInvariants.FindViolationsAsync(admin, transaction);
            Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
            await transaction.RollbackAsync(Ct);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await ExecAsync(null, $"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
        }
    }

    private static DbContext Identity(string connectionString) =>
        MigrationRunner.Modules.Single(m => m.Module == "Identity").CreateContext(connectionString);

    private async Task ExecAsync(string? database, string sql)
    {
        await using var connection = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database));
        await connection.OpenAsync(CancellationToken.None);
#pragma warning disable CA2100 // test-only SQL with generated identifiers
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private async Task<long> CountAsync(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database));
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only SQL with generated identifiers
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<string> NamesAsync(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database));
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only SQL with generated identifiers
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }
}
