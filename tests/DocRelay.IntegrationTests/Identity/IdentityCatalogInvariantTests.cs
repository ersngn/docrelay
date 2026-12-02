using DocRelay.IntegrationTests.Database;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// ADR-015 §9 (I01-T01 amendment): the identity catalog rules hold on the migrated schema, and each one fires on a
/// matching violation (negative fixtures, ADR-015 §9.6). Every mutation runs in a rolled-back transaction on a
/// per-test isolated database.
/// </summary>
public sealed class IdentityCatalogInvariantTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => db = await IsolatedDatabase.CreateAsync(fixture, nameof(IdentityCatalogInvariantTests));

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(db);

    [Fact]
    public async Task The_migrated_identity_schema_satisfies_every_rule()
    {
        Assert.Empty(await ViolationsAfterAsync(null));
    }

    [Theory]
    // ADR-015 §9.6: a mailer policy that combines SELECT and UPDATE in one FOR ALL fails rule 3.
    [InlineData("""
        DROP POLICY outbound_mailer_select ON identity.outbound_messages;
        DROP POLICY outbound_mailer_update ON identity.outbound_messages;
        CREATE POLICY outbound_mailer_update ON identity.outbound_messages FOR ALL TO docrelay_mailer
          USING (status IN ('queued', 'sending') AND expires_at > now());
        """, "identity.outbound_messages: policy outbound_mailer_update is not one of the reviewed outbound policies")]
    [InlineData("""
        CREATE POLICY open_all ON identity.outbound_messages FOR SELECT TO docrelay_control USING (true);
        """, "identity.outbound_messages: policy open_all is not one of the reviewed outbound policies")]
    [InlineData("""
        ALTER TABLE identity.outbound_messages NO FORCE ROW LEVEL SECURITY;
        """, "identity.outbound_messages: RLS must be ENABLED and FORCED")]
    [InlineData("""
        GRANT SELECT (password_hash) ON identity.users TO docrelay_control;
        """, "identity.users: docrelay_control SELECT columns")]
    [InlineData("""
        GRANT DELETE ON identity.user_tokens TO docrelay_control;
        """, "identity.user_tokens: docrelay_control holds table-level DELETE")]
    [InlineData("""
        GRANT SELECT (payload) ON identity.outbound_messages TO docrelay_control;
        """, "identity.outbound_messages: docrelay_control SELECT columns")]
    [InlineData("""
        GRANT USAGE ON SCHEMA identity TO docrelay_app;
        GRANT SELECT (id) ON identity.users TO docrelay_app;
        """, "identity.users: docrelay_app SELECT columns")]
    [InlineData("""
        GRANT USAGE ON SCHEMA identity TO docrelay_app;
        """, "identity: docrelay_app holds USAGE on the schema")]
    [InlineData("""
        ALTER TABLE identity.users ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON identity.users USING (true);
        """, "identity.users: a global Identity table carries RLS or a policy")]
    [InlineData("""
        GRANT USAGE ON SCHEMA messaging TO docrelay_control;
        GRANT SELECT (id) ON messaging.jobs TO docrelay_control;
        """, "role docrelay_control reaches messaging.jobs")]
    [InlineData("""
        GRANT SELECT (id) ON identity.users TO docrelay_mailer;
        """, "identity.users: docrelay_mailer SELECT columns")]
    public async Task Each_identity_rule_detects_a_matching_violation(string mutation, string expected)
    {
        var violations = await ViolationsAfterAsync(mutation);

        Assert.Contains(violations, v => v.Contains(expected, StringComparison.Ordinal));
    }

    private async Task<List<string>> ViolationsAfterAsync(string? mutation)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        if (mutation is not null)
        {
#pragma warning disable CA2100 // test-only constant SQL
            await using var mutate = new NpgsqlCommand(mutation, connection, transaction);
#pragma warning restore CA2100
            await mutate.ExecuteNonQueryAsync(Ct);
        }

        var violations = await CatalogInvariants.FindViolationsAsync(connection, transaction);
        await transaction.RollbackAsync(Ct);
        return violations.Where(v => v.Contains("identity", StringComparison.Ordinal) || v.Contains("docrelay_control", StringComparison.Ordinal)
            || v.Contains("docrelay_mailer", StringComparison.Ordinal)).ToList();
    }
}
