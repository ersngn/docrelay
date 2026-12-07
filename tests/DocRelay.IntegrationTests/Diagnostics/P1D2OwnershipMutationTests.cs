using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Messaging;
using Npgsql;

namespace DocRelay.IntegrationTests.Diagnostics;

/// <summary>
/// NEVER MERGE. (1) P1-D.2 negative controls of the ownership check on PostgreSQL: each planted defect is switched on
/// for one existing test, which must then fail. (2) A catalog capture of the migrated schemas, the fixed reference
/// for P1-B and P1-A. Both tests fail on purpose so that CI prints their report.
/// </summary>
public sealed class P1D2OwnershipMutationTests(PostgresFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Describe(Exception e) => $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}"[..Math.Min(170, $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}".Length)];

    private static async Task<string> RunAsync<T>(string? mutant, T instance, Func<T, Task> test)
        where T : IAsyncLifetime
    {
        await instance.InitializeAsync();
        try
        {
            Mutation.Active = mutant;
            await test(instance).WaitAsync(TimeSpan.FromSeconds(150), Ct);
            return "PASSED";
        }
        catch (Exception e)
        {
            return "FAILED " + Describe(e);
        }
        finally
        {
            Mutation.Active = null;
            try
            {
                await instance.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60), Ct);
            }
            catch (Exception)
            {
                // The report matters, not the cleanup of a throwaway database.
            }
        }
    }

    [Fact]
    public async Task Planted_ownership_defects_are_caught_by_the_tests_on_PostgreSQL()
    {
        var lines = new List<string>();

        async Task Case<T>(string? mutant, string name, Func<T> create, Func<T, Task> test)
            where T : IAsyncLifetime =>
            lines.Add($"MUTATION-REPORT mutant={mutant ?? "none"} test={name} result={await RunAsync(mutant, create(), test)}");

        TenantOwnershipTests Tenant() => new(fixture);
        ControlPlaneOwnershipTests Control() => new(fixture);

        // Controls of the harness itself: without a planted defect the same tests pass.
        await Case(null, "tenant TA-02", Tenant, t => t.A_transaction_replaced_by_a_raw_rollback_and_begin_is_an_ownership_violation());
        await Case(null, "control TA-07", Control, t => t.A_transaction_replaced_by_a_raw_rollback_and_begin_is_an_ownership_violation(true));
        await Case(null, "control TA-11", Control, t => t.A_rollback_only_transaction_refuses_a_commit_outcome());
        await Case(null, "tenant TA-21", Tenant, t => t.A_rollback_outcome_after_a_premature_commit_is_an_ownership_violation_not_the_value());

        const string plain = "plain-probe";
        await Case(plain, "tenant TA-02", Tenant, t => t.A_transaction_replaced_by_a_raw_rollback_and_begin_is_an_ownership_violation());
        await Case(plain, "tenant TA-04", Tenant, t => t.A_transaction_replaced_by_a_raw_commit_and_begin_is_an_ownership_violation_and_the_earlier_write_is_durable());
        await Case(plain, "tenant TA-12", Tenant, t => t.A_transaction_replaced_through_the_provider_api_is_an_ownership_violation());
        await Case(plain, "tenant TA-17", Tenant, t => t.A_session_reset_in_the_work_is_an_ownership_violation());
        await Case(plain, "tenant TA-25", Tenant, t => t.The_standalone_path_refuses_a_replaced_transaction_too());
        await Case(plain, "control TA-07", Control, t => t.A_transaction_replaced_by_a_raw_rollback_and_begin_is_an_ownership_violation(true));
        await Case(plain, "control TA-10", Control, t => t.A_transaction_replaced_by_a_raw_rollback_and_begin_is_an_ownership_violation(false));
        await Case(plain, "control TA-08", Control, t => t.A_transaction_replaced_by_a_raw_commit_and_begin_is_an_ownership_violation_and_the_earlier_write_is_durable(true));
        await Case(plain, "control TA-12", Control, t => t.A_transaction_replaced_through_the_provider_api_is_an_ownership_violation());
        await Case(plain, "control TA-17", Control, t => t.A_session_reset_in_the_work_is_an_ownership_violation());

        await Case("token-on-every-adoption", "tenant TA-03", Tenant, t => t.A_later_adoption_never_gives_a_replacement_transaction_the_token());

        const string session = "session-level-token";
        await Case(session, "tenant TA-02", Tenant, t => t.A_transaction_replaced_by_a_raw_rollback_and_begin_is_an_ownership_violation());
        await Case(session, "control TA-07", Control, t => t.A_transaction_replaced_by_a_raw_rollback_and_begin_is_an_ownership_violation(true));
        await Case(session, "control TA-10", Control, t => t.A_transaction_replaced_by_a_raw_rollback_and_begin_is_an_ownership_violation(false));

        await Case(session, "tenant TA-04", Tenant, t => t.A_transaction_replaced_by_a_raw_commit_and_begin_is_an_ownership_violation_and_the_earlier_write_is_durable());
        await Case(session, "control TA-08", Control, t => t.A_transaction_replaced_by_a_raw_commit_and_begin_is_an_ownership_violation_and_the_earlier_write_is_durable(true));
        await Case(session, "control TA-08 unscoped", Control, t => t.A_transaction_replaced_by_a_raw_commit_and_begin_is_an_ownership_violation_and_the_earlier_write_is_durable(false));

        await Case("probe-always", "tenant TA-19", Tenant, t => t.A_transaction_no_context_adopted_commits_without_a_token());

        const string refused = "refused-rollback-ignored";
        await Case(refused, "tenant TA-21", Tenant, t => t.A_rollback_outcome_after_a_premature_commit_is_an_ownership_violation_not_the_value());
        await Case(refused, "control TA-21", Control, t => t.A_rollback_outcome_after_a_premature_commit_is_an_ownership_violation_not_the_value());

        await Case("rollback-only-may-commit", "control TA-11", Control, t => t.A_rollback_only_transaction_refuses_a_commit_outcome());
        await Case("token-for-native", "tenant TA-24", Tenant, t => t.An_ef_native_transaction_carries_no_token());
        await Case("probe-allocates-xid", "tenant TA-14", Tenant, t => t.The_token_and_the_probe_allocate_no_transaction_id());

        Assert.Fail(string.Join("\n", lines));
    }

    /// <summary>Prints the catalog of the migrated database (the merged schemas, unchanged on this branch).</summary>
    [Fact]
    public async Task Catalog_capture_of_the_migrated_schemas()
    {
        await using var db = await IsolatedDatabase.CreateAsync(fixture, "P1CatalogCapture");
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        var lines = new List<string>();

        async Task Dump(string kind, string sql)
        {
            try
            {
#pragma warning disable CA2100 // constant diagnostic statements
                await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
                await using var reader = await command.ExecuteReaderAsync(Ct);
                while (await reader.ReadAsync(Ct))
                {
                    lines.Add($"CATALOG|{kind}|{(reader.IsDBNull(0) ? "<null>" : reader.GetString(0).ReplaceLineEndings("\\n"))}");
                }
            }
            catch (PostgresException e)
            {
                lines.Add($"CATALOG|ERROR|{kind}|{e.SqlState} {e.MessageText}");
            }
        }

        const string app = "n.nspname NOT LIKE 'pg\\_%' AND n.nspname <> 'information_schema'";
        await Dump("schema", $"SELECT n.nspname::text || '|owner=' || pg_get_userbyid(n.nspowner)::text || '|acl=' || coalesce(n.nspacl::text, '') FROM pg_namespace n WHERE {app} ORDER BY 1");
        await Dump("table", $"""
            SELECT n.nspname::text || '.' || c.relname::text || '|kind=' || c.relkind::text || '|owner=' || pg_get_userbyid(c.relowner)::text || '|rls=' || c.relrowsecurity::text || '|force=' || c.relforcerowsecurity::text
                   || '|acl=' || coalesce(c.relacl::text, '')
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE {app} AND c.relkind IN ('r', 'p', 'v', 'm', 'S') ORDER BY 1
            """);
        await Dump("column", $"""
            SELECT n.nspname::text || '.' || c.relname::text || '|' || a.attnum::text || '|' || a.attname::text || '|' || format_type(a.atttypid, a.atttypmod) || '|'
                   || CASE WHEN a.attnotnull THEN 't' ELSE 'f' END || '|' || coalesce(pg_get_expr(d.adbin, d.adrelid), '') || '|acl=' || coalesce(a.attacl::text, '')
            FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            WHERE {app} AND n.nspname <> 'identity' AND c.relkind = 'r' AND a.attnum > 0 AND NOT a.attisdropped ORDER BY n.nspname, c.relname, a.attnum
            """);
        await Dump("constraint", $"""
            SELECT n.nspname::text || '.' || c.relname::text || '|' || k.conname::text || '|' || pg_get_constraintdef(k.oid)
            FROM pg_constraint k JOIN pg_class c ON c.oid = k.conrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE {app} AND n.nspname <> 'identity' ORDER BY 1
            """);
        await Dump("index", "SELECT schemaname::text || '.' || tablename::text || '|' || indexname::text || '|' || indexdef FROM pg_indexes WHERE schemaname NOT LIKE 'pg\\_%' AND schemaname NOT IN ('information_schema', 'identity') ORDER BY 1");
        await Dump("policy", $"""
            SELECT n.nspname::text || '.' || c.relname::text || '|' || p.polname::text || '|' || p.polpermissive::text || '|' || p.polcmd::text || '|'
                   || array_to_string(ARRAY(SELECT CASE WHEN r = 0 THEN 'public' ELSE r::regrole::text END FROM unnest(p.polroles) r ORDER BY 1), ',')
                   || '|using=' || coalesce(pg_get_expr(p.polqual, p.polrelid), '<null>') || '|check=' || coalesce(pg_get_expr(p.polwithcheck, p.polrelid), '<null>')
            FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid JOIN pg_namespace n ON n.oid = c.relnamespace WHERE {app} ORDER BY 1
            """);
        await Dump("trigger", $"""
            SELECT n.nspname::text || '.' || c.relname::text || '|' || t.tgname::text || '|enabled=' || t.tgenabled::text || '|' || pg_get_triggerdef(t.oid)
            FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace WHERE {app} AND NOT t.tgisinternal ORDER BY 1
            """);
        await Dump("function", $"""
            SELECT n.nspname::text || '.' || p.proname::text || '(' || pg_get_function_identity_arguments(p.oid) || ')|owner=' || pg_get_userbyid(p.proowner)::text || '|secdef=' || p.prosecdef::text
                   || '|config=' || coalesce(array_to_string(p.proconfig, ','), '') || '|acl=' || coalesce(p.proacl::text, '') || '|md5=' || md5(pg_get_functiondef(p.oid))
            FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE {app} AND n.nspname <> 'public' ORDER BY 1
            """);
        await Dump("default-acl", "SELECT pg_get_userbyid(d.defaclrole)::text || '|' || coalesce(d.defaclnamespace::regnamespace::text, '') || '|' || d.defaclobjtype::text || '|' || d.defaclacl::text FROM pg_default_acl d ORDER BY 1");
        await Dump("role", """
            SELECT r.rolname::text || '|super=' || r.rolsuper::text || '|bypassrls=' || r.rolbypassrls::text || '|createrole=' || r.rolcreaterole::text || '|createdb=' || r.rolcreatedb::text
                   || '|login=' || r.rolcanlogin::text || '|inherit=' || r.rolinherit::text || '|config=' || coalesce(array_to_string(r.rolconfig, ','), '')
                   || '|memberof=' || coalesce((SELECT string_agg(g.rolname::text, ',' ORDER BY g.rolname) FROM pg_auth_members m JOIN pg_roles g ON g.oid = m.roleid WHERE m.member = r.oid), '')
            FROM pg_roles r WHERE r.rolname LIKE 'docrelay\_%' ORDER BY 1
            """);
        await Dump("database", "SELECT d.datname::text || '|owner=' || pg_get_userbyid(d.datdba)::text || '|acl=' || coalesce(d.datacl::text, '') FROM pg_database d WHERE d.datname = current_database()");
        await Dump("migration", $"""
            SELECT string_agg(q.line, E'\n' ORDER BY q.line) FROM (
              SELECT n.nspname::text || '.' || c.relname::text AS line FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE {app} AND c.relname = '__ef_migrations_history') q
            """);

        // The two canonical tenant expressions as the production helper renders them today (scratch tables, rolled back).
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            var scratch = string.Join('\n',
                "CREATE SCHEMA capture_canonical;",
                "CREATE TABLE capture_canonical.tenant_row (id uuid, workspace_id uuid);",
                "CREATE TABLE capture_canonical.registry_row (id uuid);",
                TenantSql.EnableTenantRowLevelSecurity("capture_canonical", "tenant_row"),
                TenantSql.EnableRegistryRowLevelSecurity("capture_canonical", "registry_row"),
                "CREATE SCHEMA capture_queue;",
                "CREATE TABLE capture_queue.jobs (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, UNIQUE (workspace_id, id));",
                MessagingSql.CreateDispatchQueue("capture_queue"),
                MessagingSql.DispatchQueuePolicies("capture_queue"));
#pragma warning disable CA2100 // production helpers on scratch schemas
            await using (var create = new NpgsqlCommand(scratch, connection, transaction))
#pragma warning restore CA2100
            {
                await create.ExecuteNonQueryAsync(Ct);
            }

            await using var read = new NpgsqlCommand("""
                SELECT n.nspname::text || '.' || c.relname::text || '|' || p.polname::text || '|' || p.polpermissive::text || '|' || p.polcmd::text || '|'
                       || array_to_string(ARRAY(SELECT CASE WHEN r = 0 THEN 'public' ELSE r::regrole::text END FROM unnest(p.polroles) r ORDER BY 1), ',')
                       || '|using=' || coalesce(pg_get_expr(p.polqual, p.polrelid), '<null>') || '|check=' || coalesce(pg_get_expr(p.polwithcheck, p.polrelid), '<null>')
                FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname IN ('capture_canonical', 'capture_queue') ORDER BY 1
                """, connection, transaction);
            await using var reader = await read.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                lines.Add($"CATALOG|helper-policy|{reader.GetString(0)}");
            }
        }

        Assert.Fail(string.Join("\n", lines));
    }
}
