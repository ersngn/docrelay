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
    // password_hash is granted since I02 (ADR-015 A8.2); a lockout or profile column is not.
    [InlineData("""
        GRANT SELECT (lockout_end) ON identity.users TO docrelay_control;
        """, "identity.users: docrelay_control SELECT columns")]
    [InlineData("""
        GRANT SELECT (password_hash) ON identity.users TO docrelay_mailer;
        """, "identity.users: docrelay_mailer SELECT columns")]
    [InlineData("""
        GRANT DELETE ON identity.sessions TO docrelay_control;
        """, "identity.sessions: docrelay_control holds table-level DELETE")]
    [InlineData("""
        GRANT UPDATE (expires_at) ON identity.sessions TO docrelay_control;
        """, "identity.sessions: docrelay_control UPDATE columns")]
    [InlineData("""
        GRANT SELECT (secret_hash) ON identity.sessions TO docrelay_app;
        """, "identity.sessions: docrelay_app SELECT columns")]
    [InlineData("""
        GRANT DELETE ON identity.user_tokens TO docrelay_control;
        """, "identity.user_tokens: docrelay_control holds table-level DELETE")]
    // I04 GR-1 (ADR-015 A11): grants and guards of the MFA tables.
    [InlineData("""
        GRANT INSERT (consumed_at) ON identity.step_up_grants TO docrelay_control;
        """, "identity.step_up_grants: docrelay_control INSERT columns")]
    [InlineData("""
        GRANT UPDATE (action) ON identity.step_up_grants TO docrelay_control;
        """, "identity.step_up_grants: docrelay_control UPDATE columns")]
    [InlineData("""
        GRANT DELETE ON identity.mfa_recovery_codes TO docrelay_control;
        """, "identity.mfa_recovery_codes: docrelay_control holds table-level DELETE")]
    [InlineData("""
        GRANT UPDATE (code_hash) ON identity.mfa_recovery_codes TO docrelay_control;
        """, "identity.mfa_recovery_codes: docrelay_control UPDATE columns")]
    [InlineData("""
        GRANT SELECT (protected_secret) ON identity.mfa_authenticators TO docrelay_mailer;
        """, "identity.mfa_authenticators: docrelay_mailer SELECT columns")]
    [InlineData("""
        ALTER TABLE identity.mfa_failure_budgets DISABLE TRIGGER mfa_failure_budgets_guard;
        """, "identity: unexpected or altered trigger [mfa_failure_budgets|mfa_failure_budgets_guard|D|")]
    [InlineData("""
        DROP TRIGGER step_up_grants_guard ON identity.step_up_grants;
        """, "identity: missing trigger [step_up_grants|step_up_grants_guard|A|")]
    [InlineData("""
        GRANT EXECUTE ON FUNCTION identity.mfa_terminal_guard() TO docrelay_control;
        """, "identity.mfa_terminal_guard: executable by docrelay_control")]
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
    // Amendment A2: the activation guard cannot be switched off, weakened, replaced or bypassed by an extra trigger.
    [InlineData("""
        ALTER TABLE identity.users DISABLE TRIGGER users_activation_guard;
        """, "identity.users: users_activation_guard trigger (ENABLE ALWAYS, BEFORE UPDATE OF) is missing or altered")]
    [InlineData("""
        ALTER TABLE identity.users ENABLE TRIGGER users_activation_guard;
        """, "identity.users: users_activation_guard trigger (ENABLE ALWAYS, BEFORE UPDATE OF) is missing or altered")]
    [InlineData("""
        GRANT SET ON PARAMETER session_replication_role TO docrelay_control;
        """, "role(s) docrelay_control may set session_replication_role")]
    [InlineData("""
        DROP TRIGGER users_activation_guard ON identity.users;
        """, "identity.users: users_activation_guard trigger (ENABLE ALWAYS, BEFORE UPDATE OF) is missing or altered")]
    [InlineData("""
        CREATE OR REPLACE FUNCTION identity.users_activation_guard() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog AS $g$ BEGIN RETURN NEW; END $g$;
        """, "identity.users: users_activation_guard function is missing or altered")]
    [InlineData("""
        ALTER FUNCTION identity.users_activation_guard() SECURITY DEFINER;
        """, "identity.users: users_activation_guard function is missing or altered")]
    [InlineData("""
        ALTER TABLE identity.users DROP CONSTRAINT ck_users_activation_state;
        """, "identity.users: ck_users_activation_state is missing or altered")]
    [InlineData("""
        ALTER TABLE identity.users ALTER COLUMN email_confirmed SET DEFAULT true;
        """, "identity.users: email_confirmed default is missing or altered")]
    [InlineData("""
        CREATE FUNCTION identity.noop() RETURNS trigger LANGUAGE plpgsql AS $n$ BEGIN RETURN NEW; END $n$;
        CREATE TRIGGER a_first BEFORE UPDATE ON identity.users FOR EACH ROW EXECUTE FUNCTION identity.noop();
        """, "identity.users: triggers on identity.users is missing or altered")]
    [InlineData("""
        GRANT EXECUTE ON FUNCTION identity.users_activation_guard() TO docrelay_control;
        """, "identity.users: EXECUTE by an application role is missing or altered")]
    // Remediation §8: independent structure and expression assertions (the reviewed IdentityCatalogExpectation, never the
    // migration scripts under test), each with a meaningful mutation.
    [InlineData("""
        ALTER POLICY outbound_self_insert ON identity.outbound_messages
          WITH CHECK (user_id = NULLIF(current_setting('app.user_id', true), '')::uuid AND status = 'queued');
        """, "identity.outbound_messages: reviewed policy outbound_self_insert is missing or altered")]
    [InlineData("""
        ALTER POLICY outbound_mailer_select ON identity.outbound_messages USING (status IN ('queued', 'sending'));
        """, "identity.outbound_messages: reviewed policy outbound_mailer_select is missing or altered")]
    [InlineData("""
        ALTER POLICY outbound_mailer_terminal_select ON identity.outbound_messages USING (status IN ('sent', 'dead'));
        """, "identity.outbound_messages: reviewed policy outbound_mailer_terminal_select is missing or altered")]
    [InlineData("""
        ALTER POLICY outbound_mailer_terminal_select ON identity.outbound_messages TO docrelay_mailer, docrelay_control;
        """, "identity.outbound_messages: reviewed policy outbound_mailer_terminal_select is missing or altered")]
    [InlineData("""
        ALTER POLICY outbound_self_select ON identity.outbound_messages TO docrelay_control, docrelay_mailer;
        """, "identity.outbound_messages: reviewed policy outbound_self_select is missing or altered")]
    [InlineData("""
        ALTER TABLE identity.outbound_messages ALTER COLUMN recipient_email TYPE varchar(512);
        """, "identity: reviewed column missing or altered [outbound_messages|4|recipient_email|character varying(256)|t|]")]
    [InlineData("""
        ALTER TABLE identity.users ALTER COLUMN locale DROP NOT NULL;
        """, "identity: reviewed column missing or altered [users|3|locale|character varying(10)|t|]")]
    [InlineData("""
        ALTER TABLE identity.users ADD COLUMN backup_password text;
        """, "identity: unexpected or altered column [users|20|backup_password|text|f|]")]
    [InlineData("""
        ALTER TABLE identity.outbound_messages ALTER COLUMN status SET DEFAULT 'sent';
        """, "identity: reviewed column missing or altered [outbound_messages|8|status")]
    [InlineData("""
        DROP INDEX identity.ix_outbound_messages_queued;
        CREATE INDEX ix_outbound_messages_queued ON identity.outbound_messages (available_at, id);
        """, "identity: reviewed index missing or altered [outbound_messages|ix_outbound_messages_queued|")]
    [InlineData("""
        DROP INDEX identity.ux_users_normalized_email;
        CREATE INDEX ux_users_normalized_email ON identity.users (normalized_email);
        """, "identity: reviewed index missing or altered [users|ux_users_normalized_email|")]
    [InlineData("""
        ALTER TABLE identity.outbound_messages DROP CONSTRAINT ck_outbound_messages_attempts;
        """, "identity: reviewed constraint missing or altered [outbound_messages|ck_outbound_messages_attempts|")]
    [InlineData("""
        ALTER TABLE identity.user_tokens DROP CONSTRAINT fk_user_tokens_users;
        ALTER TABLE identity.user_tokens ADD CONSTRAINT fk_user_tokens_users FOREIGN KEY (user_id) REFERENCES identity.users (id) ON DELETE CASCADE;
        """, "identity: reviewed constraint missing or altered [user_tokens|fk_user_tokens_users|")]
    [InlineData("""
        ALTER TABLE identity.outbound_messages DROP CONSTRAINT ck_outbound_messages_id_uuidv7;
        ALTER TABLE identity.outbound_messages ADD CONSTRAINT ck_outbound_messages_id_uuidv7 CHECK (id IS NOT NULL);
        """, "identity: reviewed constraint missing or altered [outbound_messages|ck_outbound_messages_id_uuidv7|")]
    [InlineData("""
        GRANT UPDATE (value, name) ON identity.user_tokens TO docrelay_control;
        """, "identity.user_tokens: docrelay_control UPDATE columns")]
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
