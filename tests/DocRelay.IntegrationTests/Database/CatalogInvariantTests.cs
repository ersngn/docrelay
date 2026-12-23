using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// Test classes that take locks on <c>workspace.workspaces</c> (ALTER POLICY, FK creation) run sequentially with
/// each other, and in parallel with everything else.
/// </summary>
[CollectionDefinition(Name)]
public sealed class RegistryDdlCollection
{
    public const string Name = "Workspace registry DDL (sequential within the collection)";
}

/// <summary>Runs <see cref="CatalogInvariants"/> on the real database and proves each rule detects violations.</summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class CatalogInvariantTests(PostgresFixture db)
{
    [Fact]
    public async Task Migrated_database_satisfies_all_tenant_invariants()
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);

        var violations = await CatalogInvariants.FindViolationsAsync(connection, transaction);

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
        await transaction.RollbackAsync(Ct);
    }

    [Fact]
    public async Task Each_invariant_detects_a_matching_violation()
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var bad = "invariant_bad";
        string Good(string table) => TenantCatalogExpectation.TenantPolicyDdl(bad, table);
        const string currentWorkspace = "NULLIF(current_setting('app.workspace_id', true), '')::uuid";

        await using (var setup = new NpgsqlCommand(string.Join('\n',
            $"CREATE SCHEMA {bad};",
            // registry for FKs
            $"CREATE TABLE {bad}.ws (id uuid PRIMARY KEY);",
            // 1. extra permissive policy opens the table (OR-combined)
            $"CREATE TABLE {bad}.extra_policy (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, UNIQUE (workspace_id, id));",
            Good("extra_policy"),
            $"CREATE POLICY open_all ON {bad}.extra_policy USING (true);",
            // 2. weakened canonical-looking policy
            $"CREATE TABLE {bad}.weak_policy (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, UNIQUE (workspace_id, id));",
            $"ALTER TABLE {bad}.weak_policy ENABLE ROW LEVEL SECURITY; ALTER TABLE {bad}.weak_policy FORCE ROW LEVEL SECURITY;",
            $"CREATE POLICY tenant_scope ON {bad}.weak_policy USING (workspace_id = {currentWorkspace} OR true) WITH CHECK (true);",
            // 3. policy limited to one role / command
            $"CREATE TABLE {bad}.narrow_policy (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, UNIQUE (workspace_id, id));",
            $"ALTER TABLE {bad}.narrow_policy ENABLE ROW LEVEL SECURITY; ALTER TABLE {bad}.narrow_policy FORCE ROW LEVEL SECURITY;",
            $"CREATE POLICY tenant_scope ON {bad}.narrow_policy FOR SELECT TO docrelay_app USING (workspace_id = {currentWorkspace});",
            // 4. workspace table without RLS
            $"CREATE TABLE {bad}.no_rls (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, UNIQUE (workspace_id, id));",
            // 5. RLS enabled but not forced
            $"CREATE TABLE {bad}.not_forced (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, UNIQUE (workspace_id, id));",
            Good("not_forced"),
            $"ALTER TABLE {bad}.not_forced NO FORCE ROW LEVEL SECURITY;",
            // 6. missing composite unique key and nullable workspace_id
            $"CREATE TABLE {bad}.no_unique (id uuid PRIMARY KEY, workspace_id uuid);",
            Good("no_unique"),
            // 7. FK between workspace tables without workspace_id
            $"CREATE TABLE {bad}.parent_ok (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, UNIQUE (workspace_id, id));",
            Good("parent_ok"),
            TenantCatalogExpectation.RegistryForeignKeyDdl(bad, "parent_ok"),
            $"CREATE TABLE {bad}.child_single_fk (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, parent_id uuid REFERENCES {bad}.parent_ok (id), UNIQUE (workspace_id, id));",
            Good("child_single_fk"),
            // 8. runtime-accessible table without workspace_id and without RLS (unreviewed global table)
            $"CREATE TABLE {bad}.global_unreviewed (id uuid PRIMARY KEY);",
            $"GRANT USAGE ON SCHEMA {bad} TO docrelay_app; GRANT SELECT ON {bad}.global_unreviewed TO docrelay_app;",
            // 9. (W00) shared registry policy widened back to TO PUBLIC
            "ALTER POLICY tenant_scope ON workspace.workspaces TO PUBLIC;",
            // 10. (W00) canonical tenant table without the product-registry FK
            $"CREATE TABLE {bad}.no_registry_fk (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, UNIQUE (workspace_id, id));",
            Good("no_registry_fk"),
            // 11. (W00 / ADR-015 §9 rule 4) another DocRelay role can reach a TO PUBLIC policy
            $"CREATE TABLE {bad}.reachable (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, UNIQUE (workspace_id, id));",
            Good("reachable"),
            TenantCatalogExpectation.RegistryForeignKeyDdl(bad, "reachable"),
            "CREATE ROLE docrelay_probe_reach NOLOGIN;",
            $"GRANT SELECT ON {bad}.reachable TO docrelay_probe_reach;",
            // 12. (review) column-level grant only, to a role outside the docrelay_ prefix
            $"CREATE TABLE {bad}.column_reach (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, UNIQUE (workspace_id, id));",
            Good("column_reach"),
            TenantCatalogExpectation.RegistryForeignKeyDdl(bad, "column_reach"),
            "CREATE ROLE probe_column_reader NOLOGIN;",
            $"GRANT SELECT (id) ON {bad}.column_reach TO probe_column_reader;",
            // 13. (review) PUBLIC table and column privileges
            $"CREATE TABLE {bad}.public_grant (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, UNIQUE (workspace_id, id));",
            Good("public_grant"),
            TenantCatalogExpectation.RegistryForeignKeyDdl(bad, "public_grant"),
            $"GRANT SELECT ON {bad}.public_grant TO PUBLIC;",
            $"CREATE TABLE {bad}.public_column (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, UNIQUE (workspace_id, id));",
            Good("public_column"),
            TenantCatalogExpectation.RegistryForeignKeyDdl(bad, "public_column"),
            $"GRANT SELECT (id) ON {bad}.public_column TO PUBLIC;",
            // 14. (review) TRUNCATE for a non-owner role
            $"GRANT TRUNCATE ON {bad}.parent_ok TO docrelay_probe_reach;",
            // 15. (F04 / ADR-016 Q16) an extra, TO PUBLIC policy on the global queue
            "CREATE POLICY q_public ON messaging.dispatch_queue USING (true);",
            // 16. the scheduler reaching a tenant table
            "GRANT SELECT (operation) ON messaging.idempotency_requests TO docrelay_scheduler;",
            // 17. an extra scheduler column grant on the queue
            "GRANT UPDATE (job_id) ON messaging.dispatch_queue TO docrelay_scheduler;",
            // 18. the composite job binding FK removed
            "ALTER TABLE messaging.dispatch_queue DROP CONSTRAINT fk_dispatch_queue_job;",
            // 19. a tenant table whose registry FK cascades instead of RESTRICT
            $"CREATE TABLE {bad}.cascade_fk (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, UNIQUE (workspace_id, id));",
            Good("cascade_fk"),
            $"ALTER TABLE {bad}.cascade_fk ADD CONSTRAINT fk_cascade_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces (id) ON DELETE CASCADE;",
            // 20. (P1-B) a column default of a reviewed table changed
            "ALTER TABLE messaging.jobs ALTER COLUMN attempt_fence SET DEFAULT 1;",
            // 21. (P1-B) a reviewed check constraint dropped
            "ALTER TABLE workspace.workspaces DROP CONSTRAINT ck_workspaces_version;",
            // 22. (P1-B) an unreviewed index on a reviewed table
            "CREATE INDEX ix_unreviewed ON messaging.outbox_messages (created_at);",
            // 23. (P1-B) a reviewed policy expression weakened (same name, roles and command)
            "ALTER POLICY dispatch_enqueue ON messaging.dispatch_queue WITH CHECK (true);",
            // 24. (P1-B) an unreviewed table privilege and an unreviewed column privilege for the runtime role
            "GRANT DELETE ON messaging.jobs TO docrelay_app;",
            "GRANT UPDATE (payload) ON messaging.outbox_messages TO docrelay_app;",
            // 25. (P1-B) an unreviewed role gains access to a module schema
            "GRANT USAGE ON SCHEMA contacts TO docrelay_scheduler;",
            // 26. (P1-B) a product role gains an attribute
            "ALTER ROLE docrelay_app CREATEDB;",
            // 27. (P1-B) a module schema changes its owner
            "ALTER SCHEMA audit OWNER TO docrelay_app;",
            // 28. (P1-B) PUBLIC gains access to a module schema
            "GRANT USAGE ON SCHEMA billing TO PUBLIC;",
            // 29. (P1-B) a reviewed schema grant is missing
            "REVOKE USAGE ON SCHEMA reporting FROM docrelay_app;",
            // 30. (P1-B) the other parts of a role: login, inheritance, a role-level setting, a membership
            "ALTER ROLE docrelay_scheduler NOLOGIN;",
            "ALTER ROLE docrelay_control INHERIT;",
            "ALTER ROLE docrelay_mailer SET statement_timeout = '1s';",
            "GRANT pg_monitor TO docrelay_migrator;",
            // 31. (ADR-015 A5) the consent evidence becomes readable, changeable, reachable by another role, or gets a policy
            "GRANT SELECT (version) ON identity.consent_records TO docrelay_control;",
            "GRANT UPDATE (decision) ON identity.consent_records TO docrelay_control;",
            "GRANT INSERT (recorded_at) ON identity.consent_records TO docrelay_control;",
            "GRANT SELECT (id) ON identity.consent_records TO docrelay_mailer;",
            "CREATE POLICY consent_open ON identity.consent_records USING (true);",
            // 32. (ADR-015 §9, A9) W01's shared-table and reservation rules: tenant_scope widened to PUBLIC, the control policy
            // widened to another role, schema access changed, reservation grants widened, a reservation policy opened.
            "ALTER POLICY tenant_scope ON workspace.memberships TO PUBLIC;",
            "ALTER POLICY membership_self ON workspace.memberships TO docrelay_control, docrelay_mailer;",
            "GRANT USAGE ON SCHEMA workspace TO docrelay_mailer;",
            "REVOKE USAGE ON SCHEMA workspace FROM docrelay_control;",
            "GRANT DELETE ON workspace.creation_requests TO docrelay_control;",
            "GRANT SELECT ON workspace.creation_requests TO docrelay_app;",
            "ALTER POLICY creation_request_self_update ON workspace.creation_requests USING (true);",
            // 33. (B01 CAT-B, design §5.2) the catalogue becomes writable, a tenant table gets an extra policy, loses FORCE or
            // gains DELETE, and the one-internal-trial index is dropped.
            "GRANT INSERT ON billing.prices TO docrelay_app;",
            "CREATE POLICY open_all ON billing.subscriptions USING (true);",
            "ALTER TABLE billing.entitlements NO FORCE ROW LEVEL SECURITY;",
            "GRANT DELETE ON billing.usage_ledger TO docrelay_app;",
            "DROP INDEX billing.ux_billing_subscriptions_internal_trial;",
            "CREATE FUNCTION billing.unreviewed() RETURNS int LANGUAGE sql SECURITY DEFINER AS 'SELECT 1';",
            // 34. (U01 BF-4/BF-4b, AP-1..AP-3; ADR-016 A1, ADR-015 A12.1) a catch-up table's tenant_scope back to PUBLIC (rule 4
            // fires for the scheduler), a widened or re-roled catch-up policy, a payload column or table-level read for the
            // scheduler; audit rows made updatable, created_at insertable, a guard trigger disabled, the canonical policy narrowed.
            "ALTER POLICY tenant_scope ON messaging.jobs TO PUBLIC;",
            "ALTER POLICY catch_up_scheduler_select ON messaging.outbox_messages USING (true);",
            "ALTER POLICY catch_up_scheduler_select ON messaging.inbox_messages TO docrelay_scheduler, docrelay_mailer;",
            "GRANT SELECT (payload) ON messaging.jobs TO docrelay_scheduler;",
            "GRANT SELECT ON messaging.inbox_messages TO docrelay_scheduler;",
            "GRANT UPDATE ON audit.audit_events TO docrelay_app;",
            "GRANT INSERT (created_at) ON audit.audit_events TO docrelay_app;",
            "ALTER TABLE audit.audit_events DISABLE TRIGGER audit_events_no_truncate;",
            "ALTER POLICY tenant_scope ON audit.audit_events TO docrelay_app;",
            // 35. (N01 T19/S11, design §4.3) an address becomes updatable, attempts deletable, the notifications readable by the scheduler (rule 4) and
            // visible across tenants; the backstop index of INV-1, the CHECK that closes its gap and the CHECK that erases the payload are dropped.
            "GRANT UPDATE (delivery_address) ON automation.notifications TO docrelay_app;",
            "GRANT DELETE ON automation.delivery_attempts TO docrelay_app;",
            "GRANT SELECT ON automation.notifications TO docrelay_scheduler;",
            "ALTER POLICY tenant_scope ON automation.notifications USING (true);",
            "DROP INDEX automation.uq_delivery_attempts_possible_acceptance;",
            "ALTER TABLE automation.delivery_attempts DROP CONSTRAINT ck_delivery_attempts_failed_code;",
            "ALTER TABLE automation.notifications DROP CONSTRAINT ck_notifications_payload_erased;"),
            connection, transaction))
        {
            await setup.ExecuteNonQueryAsync(Ct);
        }

        var violations = await CatalogInvariants.FindViolationsAsync(connection, transaction);
        await transaction.RollbackAsync(Ct);

        void Expect(string table, string fragment) => Assert.Contains(violations,
            v => v.StartsWith($"{bad}.{table}:", StringComparison.Ordinal) && v.Contains(fragment, StringComparison.Ordinal));

        Expect("extra_policy", "exactly one policy");
        Expect("extra_policy", "policy open_all is not the canonical");
        Expect("weak_policy", "policy tenant_scope is not the canonical");
        Expect("narrow_policy", "policy tenant_scope is not the canonical");
        Expect("no_rls", "RLS must be ENABLED and FORCED");
        Expect("not_forced", "RLS must be ENABLED and FORCED");
        Expect("no_unique", "missing UNIQUE (workspace_id, id)");
        Expect("no_unique", "workspace_id must be NOT NULL");
        Expect("child_single_fk", "must include workspace_id on both sides");
        Expect("global_unreviewed", "RLS must be ENABLED and FORCED");
        Assert.Contains(violations, v => v.StartsWith("workspace.workspaces: policy tenant_scope is not the canonical", StringComparison.Ordinal));
        Expect("no_registry_fk", "missing FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces (id)");
        Expect("reachable", "TO PUBLIC policy tenant_scope is reachable by role docrelay_probe_reach");
        Expect("column_reach", "TO PUBLIC policy tenant_scope is reachable by role probe_column_reader");
        Expect("public_grant", "PUBLIC holds a privilege");
        Expect("public_column", "PUBLIC holds a column privilege");
        Assert.Contains(violations, v => v.StartsWith("messaging.dispatch_queue: policy q_public is not one of the reviewed queue policies", StringComparison.Ordinal));
        Assert.Contains(violations, v => v == "role docrelay_scheduler reaches messaging.idempotency_requests");
        Assert.Contains(violations, v => v.StartsWith("messaging.dispatch_queue: docrelay_scheduler UPDATE columns", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("messaging.dispatch_queue: missing composite FK", StringComparison.Ordinal));
        Expect("cascade_fk", "ON DELETE RESTRICT");
        void ExpectReviewed(string scope, string kind, string fragment) => Assert.Contains(violations,
            v => v.StartsWith($"{scope}: ", StringComparison.Ordinal) && v.Contains(kind, StringComparison.Ordinal) && v.Contains(fragment, StringComparison.Ordinal));
        ExpectReviewed("messaging", "unexpected or altered column", "jobs|9|attempt_fence|integer|t|1");
        ExpectReviewed("messaging", "reviewed column missing or altered", "jobs|9|attempt_fence|integer|t|0");
        ExpectReviewed("workspace", "reviewed constraint missing or altered", "workspaces|ck_workspaces_version|");
        ExpectReviewed("messaging", "unexpected or altered index", "outbox_messages|ix_unreviewed|");
        ExpectReviewed("messaging", "unexpected or altered policy", "dispatch_queue|dispatch_enqueue|true|a|docrelay_app|using=<null>|check=true");
        ExpectReviewed("messaging", "reviewed policy missing or altered", "dispatch_queue|dispatch_enqueue|");
        ExpectReviewed("messaging", "unexpected or altered table privilege", "jobs|docrelay_app|DELETE");
        ExpectReviewed("messaging", "unexpected or altered column privilege", "outbox_messages|payload|docrelay_app|UPDATE");
        ExpectReviewed("database", "unexpected or altered schema access", "contacts|docrelay_scheduler|USAGE");
        ExpectReviewed("cluster", "unexpected or altered role", "docrelay_app|super=false|bypassrls=false|createrole=false|createdb=true");
        ExpectReviewed("database", "unexpected or altered schema access", "audit|owner|docrelay_app");
        ExpectReviewed("database", "reviewed schema access missing or altered", "audit|owner|docrelay_migrator");
        ExpectReviewed("database", "unexpected or altered schema access", "billing|public|USAGE");
        ExpectReviewed("database", "reviewed schema access missing or altered", "reporting|docrelay_app|USAGE");
        ExpectReviewed("cluster", "unexpected or altered role", "docrelay_scheduler|super=false|bypassrls=false|createrole=false|createdb=false|login=false|");
        ExpectReviewed("cluster", "unexpected or altered role", "docrelay_control|super=false|bypassrls=false|createrole=false|createdb=false|login=true|inherit=true|");
        ExpectReviewed("cluster", "unexpected or altered role", "docrelay_mailer|super=false|bypassrls=false|createrole=false|createdb=false|login=true|inherit=false|config=statement_timeout=1s|");
        ExpectReviewed("cluster", "unexpected or altered role", "|config=|memberof=pg_monitor");
        Assert.Contains(violations, v => v == "identity.consent_records: docrelay_control SELECT columns are [version], expected []");
        Assert.Contains(violations, v => v == "identity.consent_records: docrelay_control UPDATE columns are [decision], expected []");
        Assert.Contains(violations, v => v.StartsWith("identity.consent_records: docrelay_control INSERT columns are [decision,document,id,locale,recorded_at,", StringComparison.Ordinal));
        Assert.Contains(violations, v => v == "identity.consent_records: docrelay_mailer SELECT columns are [id], expected []");
        Assert.Contains(violations, v => v == "role docrelay_mailer reaches identity.consent_records");
        Assert.Contains(violations, v => v.StartsWith("identity.consent_records: a global Identity table carries RLS or a policy", StringComparison.Ordinal));

        // 32. W01 (ADR-015 §9, A9): each changed W01 rule fires.
        bool Has(string fragment) => violations.Any(v => v.Contains(fragment, StringComparison.Ordinal));
        Assert.True(Has("workspace.memberships: policy tenant_scope is not the canonical tenant_scope policy"), "memberships tenant_scope TO PUBLIC");
        Assert.True(Has("workspace.memberships: TO PUBLIC policy tenant_scope is reachable by role docrelay_control"), "rule 4 on memberships");
        Assert.True(Has("workspace.memberships: must carry exactly one PERMISSIVE SELECT policy membership_self for docrelay_control"), "control policy widened");
        Assert.True(Has("role docrelay_mailer has USAGE or CREATE on schema workspace"), "mailer schema usage");
        Assert.True(Has("workspace|docrelay_control|USAGE"), "control schema usage revoked");
        Assert.True(Has("creation_requests|docrelay_control|DELETE"), "reservation DELETE granted");
        Assert.True(Has("creation_requests|docrelay_app|SELECT"), "reservations granted to the runtime role");
        Assert.True(Has("creation_requests|creation_request_self_update|"), "reservation update policy opened");
        // 33. B01 (CAT-B): each billing rule fires.
        ExpectReviewed("billing", "unexpected or altered table privilege", "prices|docrelay_app|INSERT");
        ExpectReviewed("billing", "unexpected or altered policy", "subscriptions|open_all|");
        Assert.True(Has("billing.subscriptions: must have exactly one policy (found 2)"), "extra billing policy");
        Assert.True(Has("billing.entitlements: RLS must be ENABLED and FORCED"), "billing FORCE dropped");
        ExpectReviewed("billing", "unexpected or altered table privilege", "usage_ledger|docrelay_app|DELETE");
        ExpectReviewed("billing", "reviewed index missing or altered", "subscriptions|ux_billing_subscriptions_internal_trial|");
        ExpectReviewed("billing", "unexpected or altered function", "unreviewed|true");
        // 34. U01: each catch-up and audit rule fires.
        Assert.True(Has("messaging.jobs: policy tenant_scope is not the canonical tenant_scope policy (roles public)"), "jobs tenant_scope TO PUBLIC");
        Assert.True(Has("messaging.jobs: TO PUBLIC policy tenant_scope is reachable by role docrelay_scheduler"), "rule 4 on jobs");
        ExpectReviewed("messaging", "unexpected or altered policy", "outbox_messages|catch_up_scheduler_select|true|r|docrelay_scheduler|using=true|");
        Assert.True(Has("messaging.inbox_messages: must carry exactly one PERMISSIVE SELECT policy catch_up_scheduler_select for docrelay_scheduler"), "catch-up policy re-roled");
        Assert.True(Has("messaging.jobs: docrelay_scheduler SELECT columns are [id,idempotency_key,job_type,payload,status,workspace_id]"), "scheduler payload column");
        Assert.True(Has("role docrelay_scheduler reaches messaging.inbox_messages"), "scheduler table-level read");
        ExpectReviewed("audit", "unexpected or altered table privilege", "audit_events|docrelay_app|UPDATE");
        ExpectReviewed("audit", "unexpected or altered column privilege", "audit_events|created_at|docrelay_app|INSERT");
        ExpectReviewed("audit", "unexpected or altered trigger", "audit_events_no_truncate BEFORE TRUNCATE");
        Assert.True(Has("audit.audit_events: policy tenant_scope is not the canonical tenant_scope policy (roles docrelay_app)"), "audit policy narrowed");
        // 35. N01: each notification rule fires.
        ExpectReviewed("automation", "unexpected or altered column privilege", "notifications|delivery_address|docrelay_app|UPDATE");
        ExpectReviewed("automation", "unexpected or altered table privilege", "delivery_attempts|docrelay_app|DELETE");
        ExpectReviewed("automation", "unexpected or altered table privilege", "notifications|docrelay_scheduler|SELECT");
        Assert.True(Has("automation.notifications: TO PUBLIC policy tenant_scope is reachable by role docrelay_scheduler"), "rule 4 on notifications");
        ExpectReviewed("automation", "unexpected or altered policy", "notifications|tenant_scope|true|*|public|using=true|");
        ExpectReviewed("automation", "reviewed index missing or altered", "uq_delivery_attempts_possible_acceptance");
        ExpectReviewed("automation", "reviewed constraint missing or altered", "ck_delivery_attempts_failed_code");
        ExpectReviewed("automation", "reviewed constraint missing or altered", "ck_notifications_payload_erased");
        Expect("parent_ok", "role docrelay_probe_reach holds TRUNCATE");
        Assert.Equal([$"{bad}.parent_ok: role docrelay_probe_reach holds TRUNCATE"],
            violations.Where(v => v.StartsWith($"{bad}.parent_ok:", StringComparison.Ordinal)));
    }

    [Fact]
    public void Test_only_schemas_are_never_created_by_migrations()
    {
        var migrationSchemas = DocRelay.Migrator.MigrationRunner.Modules.Select(m => m.Schema).ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain(CatalogInvariants.TestOnlySchemas, migrationSchemas.Contains);
        Assert.Equal([ProbeSchema.Schema], CatalogInvariants.TestOnlySchemas);
    }

    [Fact]
    public async Task Runtime_role_has_no_truncate_references_or_trigger_privilege()
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p', 'v', 'm') AND n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema'
              AND (has_table_privilege($1, c.oid, 'TRUNCATE') OR has_table_privilege($1, c.oid, 'REFERENCES')
                   OR has_table_privilege($1, c.oid, 'TRIGGER'))
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Runtime });

        Assert.Equal(0L, await CountAsync(command));
    }

    [Fact]
    public async Task Runtime_role_cannot_read_migration_history()
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM pg_class c
            WHERE c.relname = $2 AND has_table_privilege($1, c.oid, 'SELECT')
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Runtime });
        command.Parameters.Add(new NpgsqlParameter { Value = ModuleDbContextOptions.MigrationsHistoryTable });

        Assert.Equal(0L, await CountAsync(command));
    }
}
