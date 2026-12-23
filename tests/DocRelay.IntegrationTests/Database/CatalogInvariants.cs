using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Persistence;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// Database-wide tenant invariants evaluated from pg_catalog. They guard every future migration:
/// <list type="number">
/// <item>Any table the runtime role can touch, and any table with workspace_id, has RLS ENABLED + FORCED
/// (unless listed in <see cref="GlobalTablesWithoutRls"/> after review).</item>
/// <item>An RLS table has exactly one policy: <c>tenant_scope</c>, PERMISSIVE, FOR ALL, TO PUBLIC, whose
/// USING and WITH CHECK equal the canonical expression (workspace_id, or id for a registry table).</item>
/// <item>workspace_id is NOT NULL and the table has UNIQUE (workspace_id, id).</item>
/// <item>A foreign key between two workspace tables includes workspace_id on both sides (composite key).</item>
/// <item>W00 / ADR-015 §9: on the shared tables (<see cref="TenantCatalogExpectation.RuntimeOnlyPolicyTables"/>), <c>tenant_scope</c>
/// applies to <c>docrelay_app</c> only; <c>TO PUBLIC</c> there is a violation. Everywhere else it stays <c>TO PUBLIC</c>.</item>
/// <item>W00 / ADR-015 §1: every <c>workspace_id</c> table has <c>FOREIGN KEY (workspace_id) REFERENCES
/// workspace.workspaces (id)</c>, except in the reviewed <see cref="TestOnlySchemas"/>.</item>
/// <item>ADR-015 §9 rule 4 (role reachability): no DocRelay role other than the runtime and migrator roles may
/// hold a privilege on a table that carries a <c>TO PUBLIC</c> policy, because that policy would apply to it too.
/// Table- and column-level grants both count; every non-superuser, non-predefined role is checked.</item>
/// <item>PUBLIC holds no table or column privilege, and no non-owner role holds TRUNCATE (it bypasses RLS).</item>
/// <item>P1-B: the reviewed schemas (messaging, workspace, identity) match their test-owned expectations exactly:
/// structure, policies and grants; every application schema has its reviewed owner and access; the product roles have
/// their reviewed attributes.</item>
/// </list>
/// Every expectation is owned by the tests (<see cref="TenantCatalogExpectation"/>,
/// <see cref="MessagingCatalogExpectation"/>, <see cref="WorkspaceCatalogExpectation"/>,
/// <see cref="IdentityCatalogExpectation"/>): none is read from, or rendered by, the production SQL under test. The
/// policy expressions are PostgreSQL's own deparse, so the comparison is exact rather than a text search.
/// </summary>
internal static class CatalogInvariants
{
    /// <summary>
    /// Reviewed global (non-tenant) tables the runtime role may read without RLS (ADR-013). Empty in F02. B01 (design §5.2,
    /// owner-approved 2026-12-20): the billing catalogue, which has no workspace column, holds no tenant data and is read-only for
    /// the runtime role; its exact structure and grants are pinned by <see cref="BillingCatalogExpectation"/>.
    /// </summary>
    public static readonly IReadOnlySet<string> GlobalTablesWithoutRls = new HashSet<string>(StringComparer.Ordinal)
    {
        "billing.plans", "billing.plan_versions", "billing.prices",
    };

    /// <summary>
    /// Test-only schemas with their own probe registry, exempt from the product-registry FK rule. Reviewed:
    /// only the F02 probe schema. It is created by the test fixture after migrations, never by a migration
    /// (asserted by <c>Test_only_schemas_are_never_created_by_migrations</c>).
    /// </summary>
    public static readonly IReadOnlySet<string> TestOnlySchemas = new HashSet<string>(StringComparer.Ordinal) { ProbeSchema.Schema };

    private const string PublicRole = "public";

    /// <summary>
    /// Reviewed non-tenant tables (ADR-015 §9 rule 3, ADR-016 §6), each pinned to its exact policies, grants and FKs.
    /// Only the global dispatch queue exists so far.
    /// </summary>
    public static readonly IReadOnlySet<string> NonTenantTables = new HashSet<string>(StringComparer.Ordinal)
    {
        "messaging.dispatch_queue",
        "identity.outbound_messages", // ADR-015 §3/§9 rule 3 (I01-T01 amendment)
        "workspace.creation_requests", // ADR-015 §3/§9 rule 3 (W01): exact policies and grants in WorkspaceCatalogExpectation
    };

    /// <summary>
    /// ADR-015 §9 rule 2 (W01): besides <c>tenant_scope TO docrelay_app</c>, each shared table carries exactly one
    /// PERMISSIVE SELECT policy for <c>docrelay_control</c>; its exact expression is pinned in <see cref="WorkspaceCatalogExpectation"/>.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ControlDirectoryPolicies = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["workspace.workspaces"] = "workspace_member_directory",
        ["workspace.memberships"] = "membership_self",
    };

    /// <summary>
    /// ADR-016 Amendment A1 (U01): besides <c>tenant_scope TO docrelay_app</c>, each catch-up table carries exactly one PERMISSIVE
    /// SELECT policy for <c>docrelay_scheduler</c>, narrowed to the subscribed pair; its exact expression is pinned in
    /// <see cref="MessagingCatalogExpectation"/>.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> SchedulerCatchUpPolicies = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["messaging.outbox_messages"] = "catch_up_scheduler_select",
        ["messaging.inbox_messages"] = "catch_up_scheduler_select",
        ["messaging.jobs"] = "catch_up_scheduler_select",
    };

    /// <summary>
    /// The global Identity account tables (ADR-015 I01-T01 amendment, owner decision D1): no tenant RLS and no policy at
    /// all; access is limited by the exact control-role column grants checked in <see cref="IdentityViolationsAsync"/>.
    /// </summary>
    public static readonly IReadOnlySet<string> GlobalIdentityTables =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "identity.users", "identity.user_tokens", "identity.consent_records", "identity.request_quotas", "identity.sessions",
            // I04 (ADR-015 A11)
            "identity.mfa_authenticators", "identity.mfa_setups", "identity.mfa_recovery_codes", "identity.mfa_challenges", "identity.mfa_failure_budgets", "identity.step_up_grants",
        };

    private const string AppSchemaFilter = "n.nspname NOT LIKE 'pg\\_%' AND n.nspname <> 'information_schema'";

    private sealed record TableFacts(uint Oid, string Name, bool Rls, bool Force, bool HasWorkspaceId,
        bool WorkspaceIdNotNull, bool HasId, bool HasTenantUnique, bool RuntimeAccess);

    private sealed record PolicyFacts(uint Table, string Name, bool Permissive, string Command, string[] Roles, string? Using, string? Check);

    public static async Task<List<string>> FindViolationsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        var (tenantExpression, registryExpression) = (TenantCatalogExpectation.TenantPolicy, TenantCatalogExpectation.RegistryPolicy);
        var tables = await TablesAsync(connection, transaction);
        var policies = await PoliciesAsync(connection, transaction);
        var violations = new List<string>();

        foreach (var t in tables)
        {
            var policiesOnTable = policies.Where(p => p.Table == t.Oid).ToList();

            if ((t.RuntimeAccess || t.HasWorkspaceId) && !(t.Rls && t.Force) && !GlobalTablesWithoutRls.Contains(t.Name))
            {
                violations.Add($"{t.Name}: RLS must be ENABLED and FORCED");
            }

            if (t.HasWorkspaceId && !t.WorkspaceIdNotNull)
            {
                violations.Add($"{t.Name}: workspace_id must be NOT NULL");
            }

            if (t.HasWorkspaceId && t.HasId && !t.HasTenantUnique)
            {
                violations.Add($"{t.Name}: missing UNIQUE (workspace_id, id)");
            }

            if (NonTenantTables.Contains(t.Name))
            {
                if (!(t.Rls && t.Force))
                {
                    violations.Add($"{t.Name}: RLS must be ENABLED and FORCED");
                }

                continue; // exact policy sets checked by DispatchQueueViolationsAsync and IdentityViolationsAsync
            }

            if (GlobalIdentityTables.Contains(t.Name))
            {
                if (t.Rls || policiesOnTable.Count > 0)
                {
                    violations.Add($"{t.Name}: a global Identity table carries RLS or a policy (not in the reviewed design)");
                }

                continue;
            }

            if (ControlDirectoryPolicies.TryGetValue(t.Name, out var controlPolicy))
            {
                var control = policiesOnTable.Where(p => p.Name == controlPolicy).ToList();
                if (control.Count != 1 || !(control[0].Permissive && control[0].Command == "r" && control[0].Roles.SequenceEqual([DatabaseRoles.Control])))
                {
                    violations.Add($"{t.Name}: must carry exactly one PERMISSIVE SELECT policy {controlPolicy} for {DatabaseRoles.Control}");
                }

                policiesOnTable = policiesOnTable.Where(p => p.Name != controlPolicy).ToList();
            }

            if (SchedulerCatchUpPolicies.TryGetValue(t.Name, out var catchUpPolicy))
            {
                var catchUp = policiesOnTable.Where(p => p.Name == catchUpPolicy).ToList();
                if (catchUp.Count != 1 || !(catchUp[0].Permissive && catchUp[0].Command == "r" && catchUp[0].Roles.SequenceEqual([DatabaseRoles.Scheduler])))
                {
                    violations.Add($"{t.Name}: must carry exactly one PERMISSIVE SELECT policy {catchUpPolicy} for {DatabaseRoles.Scheduler}");
                }

                policiesOnTable = policiesOnTable.Where(p => p.Name != catchUpPolicy).ToList();
            }

            if (TemplatesCatalogExpectation.RestrictivePolicies.TryGetValue(t.Name, out var restrictive))
            {
                // T02 design §6.4: reviewed RESTRICTIVE policies on top of the canonical tenant_scope policy. Only RESTRICTIVE
                // policies with exactly these names are set aside here; their exact text is checked against the test-owned
                // expectation (TemplatesCatalogExpectation.Policies), and a PERMISSIVE one can never be set aside.
                policiesOnTable = policiesOnTable.Where(p => !(restrictive.Contains(p.Name) && !p.Permissive)).ToList();
            }

            if (t.Rls || policiesOnTable.Count > 0)
            {
                var expected = t.HasWorkspaceId ? tenantExpression : registryExpression;
                if (policiesOnTable.Count != 1)
                {
                    violations.Add($"{t.Name}: must have exactly one policy (found {policiesOnTable.Count})");
                }

                string[] expectedRoles = TenantCatalogExpectation.RuntimeOnlyPolicyTables.Contains(t.Name) ? [DatabaseRoles.Runtime] : [PublicRole];
                foreach (var p in policiesOnTable.Where(p => !(p.Name == TenantCatalogExpectation.PolicyName && p.Permissive && p.Command == "*"
                             && p.Roles.Order(StringComparer.Ordinal).SequenceEqual(expectedRoles) && p.Using == expected && p.Check == expected)))
                {
                    violations.Add($"{t.Name}: policy {p.Name} is not the canonical tenant_scope policy (roles {string.Join(",", p.Roles)})");
                }
            }
        }

        violations.AddRange(await NonCompositeTenantForeignKeysAsync(connection, transaction));
        violations.AddRange(await MissingRegistryForeignKeysAsync(connection, transaction));
        violations.AddRange(await PublicPoliciesReachableByOtherRolesAsync(connection, transaction));
        violations.AddRange(await PublicOrTruncatePrivilegesAsync(connection, transaction));
        violations.AddRange(await DispatchQueueViolationsAsync(connection, transaction));
        violations.AddRange(await SchedulerScopeViolationsAsync(connection, transaction));
        violations.AddRange(await IdentityViolationsAsync(connection, transaction));
        violations.AddRange(await ReviewedSchemaViolationsAsync(connection, transaction));
        return violations;
    }

    private static async Task<List<TableFacts>> TablesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT c.oid, n.nspname || '.' || c.relname, c.relrowsecurity, c.relforcerowsecurity,
                   ws.attnum IS NOT NULL, coalesce(ws.attnotnull, false), idc.attnum IS NOT NULL,
                   EXISTS (SELECT 1 FROM pg_index i
                           WHERE i.indrelid = c.oid AND i.indisunique AND i.indnkeyatts = 2
                             AND i.indkey[0] = ws.attnum AND i.indkey[1] = idc.attnum),
                   has_table_privilege($1, c.oid, 'SELECT') OR has_table_privilege($1, c.oid, 'INSERT')
                     OR has_table_privilege($1, c.oid, 'UPDATE') OR has_table_privilege($1, c.oid, 'DELETE')
                     OR has_any_column_privilege($1, c.oid, 'SELECT, INSERT, UPDATE, REFERENCES')
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_attribute ws ON ws.attrelid = c.oid AND ws.attname = 'workspace_id' AND NOT ws.attisdropped
            LEFT JOIN pg_attribute idc ON idc.attrelid = c.oid AND idc.attname = 'id' AND NOT idc.attisdropped
            WHERE c.relkind IN ('r', 'p') AND {AppSchemaFilter} AND c.relname <> $2
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Runtime });
        command.Parameters.Add(new NpgsqlParameter { Value = ModuleDbContextOptions.MigrationsHistoryTable });
        var result = new List<TableFacts>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            result.Add(new TableFacts(reader.GetFieldValue<uint>(0), reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3),
                reader.GetBoolean(4), reader.GetBoolean(5), reader.GetBoolean(6), reader.GetBoolean(7), reader.GetBoolean(8)));
        }

        return result;
    }

    private static async Task<List<PolicyFacts>> PoliciesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand("""
            SELECT p.polrelid, p.polname, p.polpermissive, p.polcmd::text,
                   ARRAY(SELECT CASE WHEN r = 0 THEN 'public' ELSE r::regrole::text END FROM unnest(p.polroles) r),
                   pg_get_expr(p.polqual, p.polrelid), pg_get_expr(p.polwithcheck, p.polrelid)
            FROM pg_policy p
            """, connection, transaction);
        var result = new List<PolicyFacts>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            result.Add(new PolicyFacts(reader.GetFieldValue<uint>(0), reader.GetString(1), reader.GetBoolean(2), reader.GetString(3),
                reader.GetFieldValue<string[]>(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6)));
        }

        return result;
    }

    private static async Task<List<string>> NonCompositeTenantForeignKeysAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        // For every FK between two tables that both carry workspace_id, workspace_id must be a key column
        // on both sides at the same position.
        await using var command = new NpgsqlCommand($"""
            SELECT n.nspname || '.' || c.relname || ': foreign key ' || k.conname || ' must include workspace_id on both sides'
            FROM pg_constraint k
            JOIN pg_class c ON c.oid = k.conrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute cw ON cw.attrelid = k.conrelid AND cw.attname = 'workspace_id' AND NOT cw.attisdropped
            JOIN pg_attribute pw ON pw.attrelid = k.confrelid AND pw.attname = 'workspace_id' AND NOT pw.attisdropped
            WHERE k.contype = 'f' AND {AppSchemaFilter}
              AND NOT EXISTS (SELECT 1 FROM generate_subscripts(k.conkey, 1) s
                              WHERE k.conkey[s] = cw.attnum AND k.confkey[s] = pw.attnum)
            """, connection, transaction);
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    private static async Task<List<string>> MissingRegistryForeignKeysAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        // Every workspace_id table (outside reviewed test-only schemas) must reference the product registry
        // with a single-column FK on workspace_id.
        await using var command = new NpgsqlCommand($"""
            SELECT n.nspname || '.' || c.relname || ': missing FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces (id) ON DELETE RESTRICT'
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute ws ON ws.attrelid = c.oid AND ws.attname = 'workspace_id' AND NOT ws.attisdropped
            WHERE c.relkind IN ('r', 'p') AND {AppSchemaFilter} AND NOT (n.nspname = ANY ($1))
              AND NOT EXISTS (
                SELECT 1 FROM pg_constraint k
                JOIN pg_class rc ON rc.oid = k.confrelid JOIN pg_namespace rn ON rn.oid = rc.relnamespace
                JOIN pg_attribute ra ON ra.attrelid = k.confrelid AND ra.attnum = k.confkey[1]
                WHERE k.contype = 'f' AND k.conrelid = c.oid
                  AND rn.nspname = $2 AND rc.relname = $3
                  AND k.conkey = ARRAY[ws.attnum] AND ra.attname = 'id' AND k.confdeltype = 'r')
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = TestOnlySchemas.ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = TenantCatalogExpectation.RegistrySchema });
        command.Parameters.Add(new NpgsqlParameter { Value = TenantCatalogExpectation.RegistryTable });
        return await ReadStringsAsync(command);
    }

    private static async Task<List<string>> PublicPoliciesReachableByOtherRolesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        // ADR-015 §9 rule 4: a TO PUBLIC policy also applies to every other role. Only the runtime role (for which
        // TO PUBLIC tenant_scope is intended) and the migrator (owner) may hold privileges there. This covers
        // every non-superuser, non-predefined role, and table- or column-level grants.
        await using var command = new NpgsqlCommand($"""
            SELECT DISTINCT n.nspname || '.' || c.relname || ': TO PUBLIC policy ' || p.polname || ' is reachable by role ' || r.rolname
            FROM pg_policy p
            JOIN pg_class c ON c.oid = p.polrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_roles r ON r.rolname <> ALL ($1) AND NOT r.rolsuper AND r.rolname NOT LIKE 'pg\_%'
            WHERE 0 = ANY (p.polroles) AND {AppSchemaFilter}
              AND (has_table_privilege(r.oid, c.oid, 'SELECT, INSERT, UPDATE, DELETE')
                   OR has_any_column_privilege(r.oid, c.oid, 'SELECT, INSERT, UPDATE, REFERENCES'))
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = new[] { DatabaseRoles.Runtime, DatabaseRoles.Migrator } });
        return await ReadStringsAsync(command);
    }

    private static async Task<List<string>> PublicOrTruncatePrivilegesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        // PUBLIC holds no privilege on any application table or column, and no role except the owner holds
        // TRUNCATE (TRUNCATE bypasses RLS).
        await using var command = new NpgsqlCommand($"""
            SELECT DISTINCT n.nspname || '.' || c.relname || ': PUBLIC holds a privilege'
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            CROSS JOIN LATERAL aclexplode(coalesce(c.relacl, acldefault('r', c.relowner))) a
            WHERE c.relkind IN ('r', 'p', 'v', 'm') AND {AppSchemaFilter} AND a.grantee = 0
            UNION
            SELECT DISTINCT n.nspname || '.' || c.relname || ': PUBLIC holds a column privilege'
            FROM pg_attribute at JOIN pg_class c ON c.oid = at.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            CROSS JOIN LATERAL aclexplode(at.attacl) a
            WHERE at.attacl IS NOT NULL AND {AppSchemaFilter} AND a.grantee = 0
            UNION
            SELECT DISTINCT n.nspname || '.' || c.relname || ': role ' || r.rolname || ' holds TRUNCATE'
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_roles r ON r.oid <> c.relowner AND NOT r.rolsuper AND r.rolname NOT LIKE 'pg\_%'
            WHERE c.relkind IN ('r', 'p') AND {AppSchemaFilter} AND has_table_privilege(r.oid, c.oid, 'TRUNCATE')
            """, connection, transaction);
        return await ReadStringsAsync(command);
    }

    private sealed record QueuePolicy(string Name, bool Permissive, string Command, string Roles, string? Using, string? Check);

    /// <summary>ADR-016 §6: exact dispatch-queue policies, grants and FKs.</summary>
    private static async Task<List<string>> DispatchQueueViolationsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        var violations = new List<string>();
        const string table = "messaging.dispatch_queue";
        if (!await ExistsAsync(connection, transaction, table))
        {
            return violations;
        }

        // The reviewed, test-owned policies (never a deparse of the production SQL).
        var expected = MessagingCatalogExpectation.Policies.Select(ParsePolicy).Where(static p => p.Table == "dispatch_queue").Select(static p => p.Policy).ToHashSet();
        var actual = await QueuePoliciesAsync(connection, transaction, "messaging");

        foreach (var policy in actual.Except(expected))
        {
            violations.Add($"{table}: policy {policy.Name} is not one of the reviewed queue policies (roles {policy.Roles})");
        }

        foreach (var policy in expected.Except(actual))
        {
            violations.Add($"{table}: reviewed policy {policy.Name} is missing or altered");
        }

        // Exact column grants, and no table-level DML for any non-owner role.
        violations.AddRange(await CompareColumnGrantsAsync(connection, transaction, DatabaseRoles.Scheduler, MessagingCatalogExpectation.SchedulerQueueColumnGrants));
        violations.AddRange(await CompareColumnGrantsAsync(connection, transaction, DatabaseRoles.Runtime, MessagingCatalogExpectation.RuntimeQueueColumnGrants));
        await using (var tableGrants = new NpgsqlCommand("""
            SELECT grantee || ' holds table-level ' || privilege_type
            FROM information_schema.role_table_grants
            WHERE table_schema = 'messaging' AND table_name = 'dispatch_queue' AND grantee <> 'docrelay_migrator'
            """, connection, transaction))
        {
            violations.AddRange((await ReadStringsAsync(tableGrants)).Select(v => $"{table}: {v}"));
        }

        // Both FKs, ON DELETE RESTRICT: (workspace_hint_id, job_id) -> messaging.jobs (workspace_id, id); hint -> registry.
        await using var fks = new NpgsqlCommand("""
            SELECT
              EXISTS (SELECT 1 FROM pg_constraint k
                      WHERE k.contype = 'f' AND k.conrelid = 'messaging.dispatch_queue'::regclass
                        AND k.confrelid = 'messaging.jobs'::regclass AND k.confdeltype = 'r'
                        AND (SELECT array_agg(a.attname::text ORDER BY u.ord) FROM unnest(k.conkey) WITH ORDINALITY u(n, ord)
                             JOIN pg_attribute a ON a.attrelid = k.conrelid AND a.attnum = u.n) = ARRAY['workspace_hint_id', 'job_id']
                        AND (SELECT array_agg(a.attname::text ORDER BY u.ord) FROM unnest(k.confkey) WITH ORDINALITY u(n, ord)
                             JOIN pg_attribute a ON a.attrelid = k.confrelid AND a.attnum = u.n) = ARRAY['workspace_id', 'id']),
              EXISTS (SELECT 1 FROM pg_constraint k
                      WHERE k.contype = 'f' AND k.conrelid = 'messaging.dispatch_queue'::regclass
                        AND k.confrelid = 'workspace.workspaces'::regclass AND k.confdeltype = 'r'
                        AND (SELECT array_agg(a.attname::text) FROM unnest(k.conkey) u(n)
                             JOIN pg_attribute a ON a.attrelid = k.conrelid AND a.attnum = u.n) = ARRAY['workspace_hint_id'])
            """, connection, transaction);
        await using var reader = await fks.ExecuteReaderAsync(Ct);
        await reader.ReadAsync(Ct);
        if (!reader.GetBoolean(0))
        {
            violations.Add($"{table}: missing composite FK (workspace_hint_id, job_id) -> messaging.jobs (workspace_id, id) ON DELETE RESTRICT");
        }

        if (!reader.GetBoolean(1))
        {
            violations.Add($"{table}: missing FK workspace_hint_id -> workspace.workspaces (id) ON DELETE RESTRICT");
        }

        return violations;
    }

    /// <summary>
    /// ADR-016 §6.5, amended by Amendment A1 (U01): the scheduler reaches no relation but the queue and, through exactly the
    /// listed column <c>SELECT</c> grants (no table-level privilege, no other column privilege), the three catch-up tables; and no
    /// schema but messaging.
    /// </summary>
    private static async Task<List<string>> SchedulerScopeViolationsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        if (!await ExistsRoleAsync(connection, transaction, DatabaseRoles.Scheduler))
        {
            return [];
        }

        await using var command = new NpgsqlCommand($"""
            SELECT 'role docrelay_scheduler reaches ' || n.nspname || '.' || c.relname
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p', 'v', 'm', 'S') AND {AppSchemaFilter}
              AND NOT (n.nspname = 'messaging' AND c.relname = 'dispatch_queue')
              AND (has_table_privilege('docrelay_scheduler', c.oid, 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER')
                   OR (has_any_column_privilege('docrelay_scheduler', c.oid, 'SELECT, INSERT, UPDATE, REFERENCES')
                       AND NOT (n.nspname = 'messaging' AND c.relname = ANY ($1))))
            UNION ALL
            SELECT 'role docrelay_scheduler has USAGE on schema ' || n.nspname
            FROM pg_namespace n
            WHERE {AppSchemaFilter} AND n.nspname <> 'messaging' AND has_schema_privilege('docrelay_scheduler', n.oid, 'USAGE, CREATE')
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = MessagingCatalogExpectation.SchedulerCatchUpColumnGrants.Keys.ToArray() });
        var violations = await ReadStringsAsync(command);
        foreach (var (table, columns) in MessagingCatalogExpectation.SchedulerCatchUpColumnGrants)
        {
            violations.AddRange(await CompareColumnGrantsAsync(connection, transaction, MessagingCatalogExpectation.Schema, table, DatabaseRoles.Scheduler,
                new Dictionary<string, string[]>(StringComparer.Ordinal) { ["SELECT"] = columns }));
        }

        return violations;
    }

    private static async Task<HashSet<QueuePolicy>> QueuePoliciesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, string table = "dispatch_queue")
    {
        await using var command = new NpgsqlCommand("""
            SELECT p.polname, p.polpermissive, p.polcmd::text,
                   array_to_string(ARRAY(SELECT CASE WHEN r = 0 THEN 'public' ELSE r::regrole::text END FROM unnest(p.polroles) r ORDER BY 1), ','),
                   pg_get_expr(p.polqual, p.polrelid), pg_get_expr(p.polwithcheck, p.polrelid)
            FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = $1 AND c.relname = $2
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = schema });
        command.Parameters.Add(new NpgsqlParameter { Value = table });
        var result = new HashSet<QueuePolicy>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            // Deparse names the table's schema; normalize it so the canonical copy compares equal.
            string? Normalize(int i) => reader.IsDBNull(i) ? null : reader.GetString(i).Replace(schema + ".", "", StringComparison.Ordinal);
            result.Add(new QueuePolicy(reader.GetString(0), reader.GetBoolean(1), reader.GetString(2), reader.GetString(3), Normalize(4), Normalize(5)));
        }

        return result;
    }

    private static Task<List<string>> CompareColumnGrantsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string role, IReadOnlyDictionary<string, string[]> expected) =>
        CompareColumnGrantsAsync(connection, transaction, "messaging", "dispatch_queue", role, expected);

    private static async Task<List<string>> CompareColumnGrantsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string schema, string table, string role, IReadOnlyDictionary<string, string[]> expected)
    {
        await using var command = new NpgsqlCommand("""
            SELECT privilege_type, array_agg(column_name::text ORDER BY column_name)
            FROM information_schema.column_privileges
            WHERE table_schema = $2 AND table_name = $3 AND grantee = $1
            GROUP BY privilege_type
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = role });
        command.Parameters.Add(new NpgsqlParameter { Value = schema });
        command.Parameters.Add(new NpgsqlParameter { Value = table });
        var actual = new Dictionary<string, string[]>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                actual[reader.GetString(0)] = reader.GetFieldValue<string[]>(1);
            }
        }

        var violations = new List<string>();
        foreach (var privilege in expected.Keys.Union(actual.Keys))
        {
            var want = expected.TryGetValue(privilege, out var w) ? w.Order(StringComparer.Ordinal).ToArray() : [];
            var have = actual.TryGetValue(privilege, out var h) ? h.Order(StringComparer.Ordinal).ToArray() : [];
            if (!want.SequenceEqual(have))
            {
                violations.Add($"{schema}.{table}: {role} {privilege} columns are [{string.Join(",", have)}], expected [{string.Join(",", want)}]");
            }
        }

        return violations;
    }

    /// <summary>
    /// ADR-015 §3/§9 and its I01-T01 amendments, against the reviewed test-owned <see cref="IdentityCatalogExpectation"/>
    /// (never the migration scripts under test): exact columns, constraints and indexes; the exact outbound policy set; the
    /// activation guard; the exact column grants of every role on every identity table (none for the runtime role, nothing
    /// at table level); and the reach of the control and mailer roles (no relation or schema outside their allowlists).
    /// </summary>
    private static async Task<List<string>> IdentityViolationsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        var violations = new List<string>();
        const string outbound = "identity.outbound_messages";
        if (!await ExistsAsync(connection, transaction, outbound))
        {
            return violations;
        }

        // The reviewed, test-owned expectation (never the migration's scripts or a production helper): structure first.
        violations.AddRange(await StructureViolationsAsync(connection, transaction, IdentityCatalogExpectation.Schema,
            IdentityCatalogExpectation.Columns, IdentityCatalogExpectation.Constraints, IdentityCatalogExpectation.Indexes));

        var expected = IdentityCatalogExpectation.OutboundPolicies
            .Select(static p => new QueuePolicy(p.Name, p.Permissive, p.Command, p.Roles, p.Using, p.Check)).ToHashSet();
        string?[] expectedGuard =
        [
            IdentityCatalogExpectation.ActivationCheck,
            IdentityCatalogExpectation.GuardTrigger,
            IdentityCatalogExpectation.GuardFunction,
            IdentityCatalogExpectation.EmailConfirmedDefault,
            "1",
            null,
        ];

        // Amendment A2: the activation invariant (CHECK, the single guard trigger, its exact function, the default) and
        // no application role able to execute the function.
        var actualGuard = await ActivationGuardAsync(connection, transaction, IdentityCatalogExpectation.Schema);
        string[] guardParts = ["ck_users_activation_state", "users_activation_guard trigger (ENABLE ALWAYS, BEFORE UPDATE OF)", "users_activation_guard function", "email_confirmed default", "triggers on identity.users", "EXECUTE by an application role"];
        for (var i = 0; i < guardParts.Length; i++)
        {
            if (!string.Equals(actualGuard[i], expectedGuard[i], StringComparison.Ordinal))
            {
                violations.Add($"identity.users: {guardParts[i]} is missing or altered");
            }
        }

        // The guard must not be skippable through replication mode: no restricted role may set that parameter.
        await using (var replication = new NpgsqlCommand("""
            SELECT string_agg(r.rolname, ',' ORDER BY r.rolname) FROM pg_roles r
            WHERE r.rolname IN ('docrelay_app', 'docrelay_control', 'docrelay_mailer', 'docrelay_scheduler')
              AND has_parameter_privilege(r.oid, 'session_replication_role', 'SET')
            """, connection, transaction))
        {
            if (await replication.ExecuteScalarAsync(Ct) is string roles)
            {
                violations.Add($"role(s) {roles} may set session_replication_role");
            }
        }
        var actual = await QueuePoliciesAsync(connection, transaction, IdentityCatalogExpectation.Schema, IdentityCatalogExpectation.OutboundMessages);
        foreach (var policy in actual.Except(expected))
        {
            violations.Add($"{outbound}: policy {policy.Name} is not one of the reviewed outbound policies (roles {policy.Roles})");
        }

        foreach (var policy in expected.Except(actual))
        {
            violations.Add($"{outbound}: reviewed policy {policy.Name} is missing or altered");
        }

        string[] tables =
        [
            IdentityCatalogExpectation.Users, IdentityCatalogExpectation.UserTokens, IdentityCatalogExpectation.OutboundMessages,
            IdentityCatalogExpectation.ConsentRecords, IdentityCatalogExpectation.RequestQuotas, IdentityCatalogExpectation.Sessions,
            IdentityCatalogExpectation.MfaAuthenticators, IdentityCatalogExpectation.MfaSetups, IdentityCatalogExpectation.MfaRecoveryCodes,
            IdentityCatalogExpectation.MfaChallenges, IdentityCatalogExpectation.MfaFailureBudgets, IdentityCatalogExpectation.StepUpGrants,
        ];

        // I04 (ADR-015 A11): the monotonic guard triggers (exact, ENABLE ALWAYS) and their plain, non-executable functions.
        await using (var guards = new NpgsqlCommand("""
            SELECT c.relname || '|' || t.tgname || '|' || t.tgenabled::text || '|' || pg_get_triggerdef(t.oid)
            FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'identity' AND NOT t.tgisinternal AND t.tgname <> 'users_activation_guard'
            """, connection, transaction))
        {
            var actualGuards = (await ReadStringsAsync(guards)).ToHashSet(StringComparer.Ordinal);
            violations.AddRange(actualGuards.Except(IdentityCatalogExpectation.MfaGuardTriggers).Select(static g => $"identity: unexpected or altered trigger [{g}]"));
            violations.AddRange(IdentityCatalogExpectation.MfaGuardTriggers.Except(actualGuards).Select(static g => $"identity: missing trigger [{g}]"));
        }

        await using (var functions = new NpgsqlCommand("""
            SELECT p.proname || '|secdef=' || p.prosecdef::text || '|' || coalesce(array_to_string(p.proconfig, ','), '')
            FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname = 'identity' AND p.proname <> 'users_activation_guard'
            """, connection, transaction))
        {
            var actualFunctions = (await ReadStringsAsync(functions)).ToHashSet(StringComparer.Ordinal);
            violations.AddRange(actualFunctions.Except(IdentityCatalogExpectation.MfaGuardFunctions).Select(static f => $"identity: unexpected or altered function [{f}]"));
            violations.AddRange(IdentityCatalogExpectation.MfaGuardFunctions.Except(actualFunctions).Select(static f => $"identity: missing function [{f}]"));
        }

        await using (var execute = new NpgsqlCommand("""
            SELECT 'identity.' || p.proname || ': executable by ' || r.rolname
            FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            CROSS JOIN pg_roles r
            WHERE n.nspname = 'identity' AND r.rolname IN ('docrelay_app', 'docrelay_control', 'docrelay_mailer', 'docrelay_scheduler')
              AND has_function_privilege(r.oid, p.oid, 'EXECUTE')
            """, connection, transaction))
        {
            violations.AddRange(await ReadStringsAsync(execute));
        }
        var none = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            violations.AddRange(await CompareColumnGrantsAsync(connection, transaction, IdentityCatalogExpectation.Schema, table, DatabaseRoles.Control,
                IdentityCatalogExpectation.ControlColumnGrants.TryGetValue(table, out var control) ? control : none));
            violations.AddRange(await CompareColumnGrantsAsync(connection, transaction, IdentityCatalogExpectation.Schema, table, DatabaseRoles.Mailer,
                IdentityCatalogExpectation.MailerColumnGrants.TryGetValue(table, out var mailer) ? mailer : none));
            violations.AddRange(await CompareColumnGrantsAsync(connection, transaction, IdentityCatalogExpectation.Schema, table, DatabaseRoles.Runtime, none));
            violations.AddRange(await CompareColumnGrantsAsync(connection, transaction, IdentityCatalogExpectation.Schema, table, DatabaseRoles.Scheduler, none));
        }

        await using (var tableGrants = new NpgsqlCommand("""
            SELECT table_schema || '.' || table_name || ': ' || grantee || ' holds table-level ' || privilege_type
            FROM information_schema.role_table_grants
            WHERE table_schema = 'identity' AND grantee <> 'docrelay_migrator'
              -- ADR-015 Amendment A6: the bounded purge of expired quota windows (DELETE has no column form).
              AND NOT (table_name = 'request_quotas' AND grantee = 'docrelay_control' AND privilege_type = 'DELETE')
            """, connection, transaction))
        {
            violations.AddRange(await ReadStringsAsync(tableGrants));
        }

        // Reach: the control role only the identity tables and, since W01, the workspace directory columns and
        // creation_requests (their exact column grants are pinned in WorkspaceCatalogExpectation); the mailer only the
        // outbound table; neither any other table, sequence, view or schema.
        foreach (var (role, allowed, schemas) in new[]
                 {
                     (DatabaseRoles.Control,
                         new[] { "identity.users", "identity.user_tokens", "identity.outbound_messages", "identity.consent_records", "identity.request_quotas", "identity.sessions",
                                 "identity.mfa_authenticators", "identity.mfa_setups", "identity.mfa_recovery_codes", "identity.mfa_challenges", "identity.mfa_failure_budgets", "identity.step_up_grants",
                                 "workspace.workspaces", "workspace.memberships", "workspace.creation_requests" },
                         new[] { "identity", "workspace" }),
                     (DatabaseRoles.Mailer, new[] { "identity.outbound_messages" }, new[] { "identity" }),
                 })
        {
            if (!await ExistsRoleAsync(connection, transaction, role))
            {
                violations.Add($"role {role} does not exist");
                continue;
            }

            await using var reach = new NpgsqlCommand($"""
                SELECT 'role ' || $1 || ' reaches ' || n.nspname || '.' || c.relname
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE c.relkind IN ('r', 'p', 'v', 'm', 'S') AND {AppSchemaFilter}
                  AND NOT (n.nspname || '.' || c.relname = ANY ($2))
                  AND (has_table_privilege($1, c.oid, 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER')
                       OR has_any_column_privilege($1, c.oid, 'SELECT, INSERT, UPDATE, REFERENCES'))
                UNION ALL
                SELECT 'role ' || $1 || ' has USAGE or CREATE on schema ' || n.nspname
                FROM pg_namespace n
                WHERE {AppSchemaFilter} AND (NOT (n.nspname = ANY ($3)) AND has_schema_privilege($1, n.oid, 'USAGE')
                                             OR has_schema_privilege($1, n.oid, 'CREATE'))
                """, connection, transaction);
            reach.Parameters.Add(new NpgsqlParameter { Value = role });
            reach.Parameters.Add(new NpgsqlParameter { Value = allowed });
            reach.Parameters.Add(new NpgsqlParameter { Value = schemas });
            violations.AddRange(await ReadStringsAsync(reach));
        }

        // The runtime role has no identity access at all, not even schema USAGE.
        await using (var runtime = new NpgsqlCommand("SELECT has_schema_privilege('docrelay_app', 'identity', 'USAGE')", connection, transaction))
        {
            if (await runtime.ExecuteScalarAsync(Ct) is true)
            {
                violations.Add("identity: docrelay_app holds USAGE on the schema");
            }
        }

        return violations;
    }

    private static async Task<string?[]> ActivationGuardAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema)
    {
        await using var command = new NpgsqlCommand("""
            WITH t AS (SELECT format('%I.users', $1::text)::regclass AS rel)
            SELECT
              (SELECT pg_get_constraintdef(k.oid) FROM pg_constraint k, t WHERE k.conrelid = t.rel AND k.conname = 'ck_users_activation_state'),
              (SELECT replace(pg_get_triggerdef(g.oid), $1 || '.', '') || '|enabled=' || g.tgenabled::text FROM pg_trigger g, t
               WHERE g.tgrelid = t.rel AND g.tgname = 'users_activation_guard'),
              (SELECT p.prosrc || '|secdef=' || p.prosecdef || '|' || coalesce(array_to_string(p.proconfig, ','), '')
               FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = $1 AND p.proname = 'users_activation_guard'),
              (SELECT pg_get_expr(d.adbin, d.adrelid) FROM pg_attrdef d JOIN pg_attribute a ON a.attrelid = d.adrelid AND a.attnum = d.adnum, t
               WHERE d.adrelid = t.rel AND a.attname = 'email_confirmed'),
              (SELECT count(*)::text FROM pg_trigger g, t WHERE g.tgrelid = t.rel AND NOT g.tgisinternal),
              (SELECT string_agg(r.rolname, ',' ORDER BY r.rolname) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
               JOIN pg_roles r ON r.rolname IN ('docrelay_app', 'docrelay_control', 'docrelay_mailer', 'docrelay_scheduler')
               WHERE n.nspname = $1 AND p.proname = 'users_activation_guard' AND has_function_privilege(r.oid, p.oid, 'EXECUTE'))
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = schema });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        await reader.ReadAsync(Ct);
        return Enumerable.Range(0, 6).Select(i => reader.IsDBNull(i) ? null : reader.GetString(i)).ToArray();
    }

    /// <summary>Exact-set comparison of catalog facts: every unexpected and every missing entry is a violation.</summary>
    private static IEnumerable<string> Diff(string schema, string kind, IReadOnlySet<string> expected, List<string> actual) =>
        actual.Except(expected).Select(f => $"{schema}: unexpected or altered {kind} [{f}]")
            .Concat(expected.Except(actual).Select(f => $"{schema}: reviewed {kind} missing or altered [{f}]"));

    /// <summary>Columns, constraints and indexes of one schema against its reviewed expectation.</summary>
    private static async Task<List<string>> StructureViolationsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema,
        IReadOnlySet<string> columns, IReadOnlySet<string> constraints, IReadOnlySet<string> indexes)
    {
        var violations = new List<string>();
        violations.AddRange(Diff(schema, "column", columns, await ReadStringsAsync(connection, transaction, schema, """
            SELECT c.relname || '|' || a.attnum || '|' || a.attname || '|' || format_type(a.atttypid, a.atttypmod) || '|'
                   || CASE WHEN a.attnotnull THEN 't' ELSE 'f' END || '|' || coalesce(pg_get_expr(d.adbin, d.adrelid), '')
            FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            WHERE n.nspname = $1 AND c.relkind = 'r' AND c.relname <> '__ef_migrations_history' AND a.attnum > 0 AND NOT a.attisdropped
            """)));
        violations.AddRange(Diff(schema, "constraint", constraints, await ReadStringsAsync(connection, transaction, schema, """
            SELECT c.relname || '|' || k.conname || '|' || pg_get_constraintdef(k.oid)
            FROM pg_constraint k JOIN pg_class c ON c.oid = k.conrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = $1 AND c.relname <> '__ef_migrations_history'
            """)));
        violations.AddRange(Diff(schema, "index", indexes, await ReadStringsAsync(connection, transaction, schema, """
            SELECT tablename || '|' || indexname || '|' || indexdef FROM pg_indexes
            WHERE schemaname = $1 AND tablename <> '__ef_migrations_history'
            """)));
        return violations;
    }

    /// <summary>Policies and the privileges of every role other than the owner, of one schema, against its expectation.</summary>
    private static async Task<List<string>> AccessViolationsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema,
        IReadOnlySet<string> policies, IReadOnlySet<string> tableGrants, IReadOnlySet<string> columnGrants)
    {
        var violations = new List<string>();
        violations.AddRange(Diff(schema, "policy", policies, await ReadStringsAsync(connection, transaction, schema, """
            SELECT c.relname::text || '|' || p.polname::text || '|' || p.polpermissive::text || '|' || p.polcmd::text || '|'
                   || array_to_string(ARRAY(SELECT CASE WHEN r = 0 THEN 'public' ELSE r::regrole::text END FROM unnest(p.polroles) r ORDER BY 1), ',')
                   || '|using=' || coalesce(pg_get_expr(p.polqual, p.polrelid), '<null>') || '|check=' || coalesce(pg_get_expr(p.polwithcheck, p.polrelid), '<null>')
            FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = $1
            """)));
        violations.AddRange(Diff(schema, "table privilege", tableGrants, await ReadStringsAsync(connection, transaction, schema, """
            SELECT c.relname::text || '|' || coalesce(g.rolname::text, 'public') || '|' || a.privilege_type
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            CROSS JOIN LATERAL aclexplode(c.relacl) a LEFT JOIN pg_roles g ON g.oid = a.grantee
            WHERE n.nspname = $1 AND c.relkind = 'r' AND c.relname <> '__ef_migrations_history' AND a.grantee <> c.relowner
            """)));
        violations.AddRange(Diff(schema, "column privilege", columnGrants, await ReadStringsAsync(connection, transaction, schema, """
            SELECT c.relname::text || '|' || t.attname::text || '|' || coalesce(g.rolname::text, 'public') || '|' || a.privilege_type
            FROM pg_attribute t JOIN pg_class c ON c.oid = t.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            CROSS JOIN LATERAL aclexplode(t.attacl) a LEFT JOIN pg_roles g ON g.oid = a.grantee
            WHERE n.nspname = $1 AND c.relkind = 'r' AND c.relname <> '__ef_migrations_history' AND t.attnum > 0 AND NOT t.attisdropped
              AND a.grantee <> c.relowner
            """)));
        return violations;
    }

    /// <summary>
    /// P1-B: the messaging and workspace schemas against their expectations; the owner and access of every application
    /// schema; the attributes of the product roles.
    /// </summary>
    private static async Task<List<string>> ReviewedSchemaViolationsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        var violations = new List<string>();
        violations.AddRange(await StructureViolationsAsync(connection, transaction, MessagingCatalogExpectation.Schema,
            MessagingCatalogExpectation.Columns, MessagingCatalogExpectation.Constraints, MessagingCatalogExpectation.Indexes));
        violations.AddRange(await AccessViolationsAsync(connection, transaction, MessagingCatalogExpectation.Schema,
            MessagingCatalogExpectation.Policies, MessagingCatalogExpectation.TableGrants, MessagingCatalogExpectation.ColumnGrants));
        violations.AddRange(await StructureViolationsAsync(connection, transaction, TemplatesCatalogExpectation.Schema,
            TemplatesCatalogExpectation.Columns, TemplatesCatalogExpectation.Constraints, TemplatesCatalogExpectation.Indexes));
        violations.AddRange(await AccessViolationsAsync(connection, transaction, TemplatesCatalogExpectation.Schema,
            TemplatesCatalogExpectation.Policies, TemplatesCatalogExpectation.TableGrants, TemplatesCatalogExpectation.ColumnGrants));
        // T03 (design T03 §5.3, §5.4; CAT-1): exactly the two guard triggers, ENABLE ALWAYS, and their functions (invoker, pinned
        // search_path, reviewed bodies by digest, no application role may execute them).
        violations.AddRange(Diff(TemplatesCatalogExpectation.Schema, "trigger", TemplatesCatalogExpectation.Triggers,
            await ReadStringsAsync(connection, transaction, TemplatesCatalogExpectation.Schema, """
                SELECT c.relname || '|' || pg_get_triggerdef(g.oid) || '|' || g.tgenabled::text
                FROM pg_trigger g JOIN pg_class c ON c.oid = g.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = $1 AND NOT g.tgisinternal
                """)));
        violations.AddRange(Diff(TemplatesCatalogExpectation.Schema, "function", TemplatesCatalogExpectation.TriggerFunctions,
            await ReadStringsAsync(connection, transaction, TemplatesCatalogExpectation.Schema, """
                SELECT p.proname || '|' || p.prosecdef::text || '|' || coalesce(array_to_string(p.proconfig, ','), '') || '|' || md5(p.prosrc) || '|'
                       || coalesce((SELECT string_agg(r.rolname, ',' ORDER BY r.rolname) FROM pg_roles r
                                    WHERE r.rolname IN ('docrelay_app', 'docrelay_control', 'docrelay_mailer', 'docrelay_scheduler')
                                      AND has_function_privilege(r.oid, p.oid, 'EXECUTE')), '')
                FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                WHERE n.nspname = $1
                """)));
        // B01-T01 (design §5.2; CAT-B): the billing catalogue and tenant tables, their policies and exact grants.
        violations.AddRange(await StructureViolationsAsync(connection, transaction, BillingCatalogExpectation.Schema,
            BillingCatalogExpectation.Columns, BillingCatalogExpectation.Constraints, BillingCatalogExpectation.Indexes));
        violations.AddRange(await AccessViolationsAsync(connection, transaction, BillingCatalogExpectation.Schema,
            BillingCatalogExpectation.Policies, BillingCatalogExpectation.TableGrants, BillingCatalogExpectation.ColumnGrants));
        violations.AddRange(Diff(BillingCatalogExpectation.Schema, "trigger", BillingCatalogExpectation.Triggers,
            await ReadStringsAsync(connection, transaction, BillingCatalogExpectation.Schema, """
                SELECT c.relname || '|' || pg_get_triggerdef(g.oid) || '|' || g.tgenabled::text
                FROM pg_trigger g JOIN pg_class c ON c.oid = g.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = $1 AND NOT g.tgisinternal
                """)));
        violations.AddRange(Diff(BillingCatalogExpectation.Schema, "function", BillingCatalogExpectation.Functions,
            await ReadStringsAsync(connection, transaction, BillingCatalogExpectation.Schema, """
                SELECT p.proname || '|' || p.prosecdef::text FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = $1
                """)));
        // U01-T01 (design §5.1; AP-1, AP-3): the audit table, its canonical policy, append-only grants, guard triggers and function.
        violations.AddRange(await StructureViolationsAsync(connection, transaction, AuditCatalogExpectation.Schema,
            AuditCatalogExpectation.Columns, AuditCatalogExpectation.Constraints, AuditCatalogExpectation.Indexes));
        violations.AddRange(await AccessViolationsAsync(connection, transaction, AuditCatalogExpectation.Schema,
            AuditCatalogExpectation.Policies, AuditCatalogExpectation.TableGrants, AuditCatalogExpectation.ColumnGrants));
        violations.AddRange(Diff(AuditCatalogExpectation.Schema, "trigger", AuditCatalogExpectation.Triggers,
            await ReadStringsAsync(connection, transaction, AuditCatalogExpectation.Schema, """
                SELECT c.relname || '|' || pg_get_triggerdef(g.oid) || '|' || g.tgenabled::text
                FROM pg_trigger g JOIN pg_class c ON c.oid = g.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = $1 AND NOT g.tgisinternal
                """)));
        violations.AddRange(Diff(AuditCatalogExpectation.Schema, "function", AuditCatalogExpectation.Functions,
            await ReadStringsAsync(connection, transaction, AuditCatalogExpectation.Schema, """
                SELECT p.proname || '|' || p.prosecdef::text || '|' || coalesce(array_to_string(p.proconfig, ','), '') || '|' || md5(p.prosrc) || '|'
                       || coalesce((SELECT string_agg(r.rolname, ',' ORDER BY r.rolname) FROM pg_roles r
                                    WHERE r.rolname IN ('docrelay_app', 'docrelay_control', 'docrelay_mailer', 'docrelay_scheduler')
                                      AND has_function_privilege(r.oid, p.oid, 'EXECUTE')), '')
                FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                WHERE n.nspname = $1
                """)));
        // N01 (design §4.3; T19, S11): the notifications and delivery attempts, their canonical policies and exact column grants; no trigger, no function.
        violations.AddRange(await StructureViolationsAsync(connection, transaction, AutomationCatalogExpectation.Schema,
            AutomationCatalogExpectation.Columns, AutomationCatalogExpectation.Constraints, AutomationCatalogExpectation.Indexes));
        violations.AddRange(await AccessViolationsAsync(connection, transaction, AutomationCatalogExpectation.Schema,
            AutomationCatalogExpectation.Policies, AutomationCatalogExpectation.TableGrants, AutomationCatalogExpectation.ColumnGrants));
        violations.AddRange(Diff(AutomationCatalogExpectation.Schema, "trigger", AutomationCatalogExpectation.Triggers,
            await ReadStringsAsync(connection, transaction, AutomationCatalogExpectation.Schema, """
                SELECT c.relname || '|' || pg_get_triggerdef(g.oid) || '|' || g.tgenabled::text
                FROM pg_trigger g JOIN pg_class c ON c.oid = g.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = $1 AND NOT g.tgisinternal
                """)));
        violations.AddRange(Diff(AutomationCatalogExpectation.Schema, "function", AutomationCatalogExpectation.Functions,
            await ReadStringsAsync(connection, transaction, AutomationCatalogExpectation.Schema, """
                SELECT p.proname || '|' || p.prosecdef::text FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = $1
                """)));
        violations.AddRange(await StructureViolationsAsync(connection, transaction, WorkspaceCatalogExpectation.Schema,
            WorkspaceCatalogExpectation.Columns, WorkspaceCatalogExpectation.Constraints, WorkspaceCatalogExpectation.Indexes));
        violations.AddRange(await AccessViolationsAsync(connection, transaction, WorkspaceCatalogExpectation.Schema,
            WorkspaceCatalogExpectation.Policies, WorkspaceCatalogExpectation.TableGrants, WorkspaceCatalogExpectation.ColumnGrants));

        await using (var access = new NpgsqlCommand($"""
            SELECT n.nspname::text || '|owner|' || pg_get_userbyid(n.nspowner)::text
            FROM pg_namespace n WHERE {AppSchemaFilter} AND n.nspname <> 'public' AND NOT (n.nspname = ANY ($1))
            UNION ALL
            SELECT n.nspname::text || '|' || coalesce(g.rolname::text, 'public') || '|' || a.privilege_type
            FROM pg_namespace n CROSS JOIN LATERAL aclexplode(n.nspacl) a LEFT JOIN pg_roles g ON g.oid = a.grantee
            WHERE {AppSchemaFilter} AND n.nspname <> 'public' AND NOT (n.nspname = ANY ($1)) AND a.grantee <> n.nspowner
            """, connection, transaction))
        {
            access.Parameters.Add(new NpgsqlParameter { Value = TestOnlySchemas.ToArray() });
            violations.AddRange(Diff("database", "schema access", TenantCatalogExpectation.SchemaAccess, await ReadStringsAsync(access)));
        }

        await using var roles = new NpgsqlCommand("""
            SELECT r.rolname::text || '|super=' || r.rolsuper::text || '|bypassrls=' || r.rolbypassrls::text || '|createrole=' || r.rolcreaterole::text
                   || '|createdb=' || r.rolcreatedb::text || '|login=' || r.rolcanlogin::text || '|inherit=' || r.rolinherit::text
                   || '|config=' || coalesce(array_to_string(r.rolconfig, ','), '')
                   || '|memberof=' || coalesce((SELECT string_agg(m.roleid::regrole::text, ',' ORDER BY 1) FROM pg_auth_members m WHERE m.member = r.oid), '')
            FROM pg_roles r WHERE r.rolname = ANY ($1)
            """, connection, transaction);
        roles.Parameters.Add(new NpgsqlParameter { Value = TenantCatalogExpectation.Roles.Select(static r => r[..r.IndexOf('|', StringComparison.Ordinal)]).ToArray() });
        violations.AddRange(Diff("cluster", "role", TenantCatalogExpectation.Roles, await ReadStringsAsync(roles)));
        return violations;
    }

    /// <summary>Parses a policy line of an expectation: <c>table|name|permissive|command|roles|using=…|check=…</c>.</summary>
    private static (string Table, QueuePolicy Policy) ParsePolicy(string line)
    {
        var check = line.LastIndexOf("|check=", StringComparison.Ordinal);
        var use = line.LastIndexOf("|using=", check, StringComparison.Ordinal);
        var head = line[..use].Split('|');
        string? Expression(string text) => text == "<null>" ? null : text;
        return (head[0], new QueuePolicy(head[1], bool.Parse(head[2]), head[3], head[4], Expression(line[(use + 7)..check]), Expression(line[(check + 7)..])));
    }

    private static async Task<List<string>> ReadStringsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, string sql)
    {
#pragma warning disable CA2100 // test-only constant catalog SQL
        await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter { Value = schema });
        return await ReadStringsAsync(command);
    }

    private static async Task<List<string>> ReadStringsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
#pragma warning disable CA2100 // test-only constant catalog SQL
        await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        return await ReadStringsAsync(command);
    }

    private static async Task<bool> ExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string qualified)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass($1) IS NOT NULL", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = qualified });
        return await command.ExecuteScalarAsync(Ct) is true;
    }

    private static async Task<bool> ExistsRoleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string role)
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = $1)", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = role });
        return await command.ExecuteScalarAsync(Ct) is true;
    }

    private static async Task<List<string>> ReadStringsAsync(NpgsqlCommand command)
    {
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }
}
