using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// Automated gates of docs/development/BACKEND_ENGINEERING_STANDARDS.md that the project-reference rules cannot see. They
/// read compiled IL and metadata (<see cref="IlCalls"/>), not source text. What cannot be automated is listed in the
/// standard's review checklist.
/// </summary>
public sealed partial class BackendStandardsTests
{
    private static readonly List<Assembly> Assemblies = IlCalls.DocRelayAssemblies();
    private static readonly string Root = ProjectGraph.FindRepositoryRoot();

    // ---- Use-case placement -----------------------------------------------------------------------------------------

    /// <summary>
    /// F04 job machinery (merged baseline, standard §Technical debt): generic handlers of the BuildingBlocks job runtime, not
    /// module use cases. A new entry needs review against the standard.
    /// </summary>
    private static readonly HashSet<string> HandlerBaseline = new(StringComparer.Ordinal)
    {
        "DocRelay.BuildingBlocks.Infrastructure.Jobs.StartJobHandler",
        // N01 design §4.5 (ADR-016 Amendment A2): the fourth job command, between Start and the provider call.
        "DocRelay.BuildingBlocks.Infrastructure.Jobs.PrepareExternalStepHandler",
        "DocRelay.BuildingBlocks.Infrastructure.Jobs.CompleteJobHandler",
        "DocRelay.BuildingBlocks.Infrastructure.Jobs.FinalizeDeadJobHandler",
        // U01 design §5.4 step 5 (focused review R-5): the consumer catch-up requests live next to OutboxPublishJob, because
        // Outbox.NewJob and EnqueuePointerAsync are internal to BuildingBlocks.Infrastructure (ADR-016 Amendment A1).
        "DocRelay.BuildingBlocks.Infrastructure.Jobs.ScheduleCatchUpHandler",
        "DocRelay.BuildingBlocks.Infrastructure.Jobs.VerifyCatchUpHandler",
    };

    private static readonly string[] HandlerContracts =
    [
        "DocRelay.BuildingBlocks.Application.Cqrs.ICommandHandler`2",
        "DocRelay.BuildingBlocks.Application.Cqrs.IQueryHandler`2",
        "DocRelay.BuildingBlocks.Application.Messaging.IIntegrationEventHandler`1",
        "DocRelay.BuildingBlocks.Application.Idempotency.IIdempotentHandler`2",
    ];

    [Fact]
    public void Use_case_handlers_live_in_their_module_application_layer()
    {
        var handlers = Assemblies.SelectMany(static a => a.GetTypes())
            .Where(static t => t is { IsClass: true, IsAbstract: false } && t.GetInterfaces()
                .Any(static i => i.IsGenericType && HandlerContracts.Contains(i.GetGenericTypeDefinition().FullName)))
            .ToList();
        Assert.Contains(handlers, static t => t.Name == "RegisterHandler"); // the scan sees module handlers

        var misplaced = handlers
            .Where(static t => DependencyRules.Classify(t.Assembly.GetName().Name!) is not { Kind: ProjectKind.Module, Layer: Layer.Application })
            .Select(static t => t.FullName!)
            .Where(static name => !HandlerBaseline.Contains(name))
            .ToList();

        Assert.True(misplaced.Count == 0, "handlers outside a module Application layer: " + string.Join(", ", misplaced));
        Assert.All(HandlerBaseline, name => Assert.Contains(handlers, t => t.FullName == name)); // no stale baseline entries
    }

    // ---- Module persistence ownership --------------------------------------------------------------------------------

    [Fact]
    public void Module_contexts_live_in_infrastructure_and_map_only_their_own_entities()
    {
        var factories = Assemblies.SelectMany(static a => a.GetTypes())
            .Where(static t => !t.IsAbstract && t.GetInterfaces().Any(static i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDesignTimeDbContextFactory<>)))
            .ToList();
        Assert.Contains(factories, static f => f.Name == "IdentityModuleDbContextDesignTimeFactory");

        var violations = new List<string>();
        foreach (var factory in factories)
        {
            using var context = (DbContext)factory.GetMethod("CreateDbContext")!.Invoke(Activator.CreateInstance(factory, nonPublic: true), [Array.Empty<string>()])!;
            var owner = context.GetType().Assembly;
            if (DependencyRules.Classify(owner.GetName().Name!) is not ({ Kind: ProjectKind.Module, Layer: Layer.Infrastructure } or { Kind: ProjectKind.BuildingBlocksInfrastructure }))
            {
                violations.Add($"{context.GetType().FullName} is not in an Infrastructure assembly");
            }

            // Entities are the context's own types or framework types (ASP.NET Core Identity's token row), never another
            // module's (no cross-module EF entity access).
            violations.AddRange(context.Model.GetEntityTypes()
                .Select(static e => e.ClrType)
                .Where(t => t.Assembly != owner && t.Assembly.GetName().Name!.StartsWith("DocRelay.", StringComparison.Ordinal))
                .Select(t => $"{context.GetType().Name} maps {t.FullName} from {t.Assembly.GetName().Name}"));
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void No_code_outside_a_module_infrastructure_uses_that_module_context()
    {
        var contexts = Assemblies.SelectMany(static a => a.GetTypes()).Where(static t => typeof(DbContext).IsAssignableFrom(t)).ToHashSet();
        var violations = Assemblies
            .SelectMany(IlCalls.CallSites)
            .Where(c => c.Callee.DeclaringType is { } d && contexts.Contains(d) && c.OwnerType.Assembly != d.Assembly
                && !typeof(DbContext).IsAssignableFrom(c.OwnerType) && !IsHost(c.OwnerType.Assembly))
            .Select(static c => $"{c.Owner} -> {c.Callee.DeclaringType!.Name}.{c.Callee.Name}")
            .Distinct()
            .ToList();

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    private static bool IsHost(Assembly assembly) => DependencyRules.Classify(assembly.GetName().Name!).Kind == ProjectKind.Host;

    // ---- Raw SQL inventory -------------------------------------------------------------------------------------------

    /// <summary>
    /// Every runtime raw-SQL call site (EF raw SQL APIs and ADO.NET commands), per owning member and API, matches
    /// docs/development/RAW_SQL_INVENTORY.md exactly. Migrations are governed separately (frozen scripts).
    /// </summary>
    [Fact]
    public void Runtime_raw_sql_matches_the_reviewed_inventory_exactly()
    {
        var scanned = RawSqlSites()
            .GroupBy(static s => (s.Owner, s.Api))
            .ToDictionary(static g => g.Key, static g => g.Count());
        var inventory = Inventory().ToDictionary(static e => (e.Member, e.Api), static e => e.Sites);

        var unlisted = scanned.Where(s => !inventory.TryGetValue(s.Key, out var n) || n != s.Value)
            .Select(static s => $"| {s.Key.Owner} | {s.Key.Api} | {s.Value} |");
        var stale = inventory.Where(e => !scanned.TryGetValue(e.Key, out var n) || n != e.Value)
            .Select(static e => $"{e.Key.Member} {e.Key.Api} ×{e.Value}");

        Assert.True(!unlisted.Any() && !stale.Any(),
            "raw SQL not matching the inventory:\n" + string.Join("\n", unlisted) + "\nstale inventory entries:\n" + string.Join("\n", stale));
    }

    [Fact]
    public void The_il_scan_resolves_every_call_site()
    {
        _ = Assemblies.SelectMany(IlCalls.CallSites).Count();
        Assert.Empty(IlCalls.Unresolved);
    }

    // ---- Transaction lifecycles (P1-D) --------------------------------------------------------------------------------

    private static bool IsTransactionLifecycle(MethodBase callee) => callee.DeclaringType?.FullName switch
    {
        "System.Data.Common.DbTransaction" or "Npgsql.NpgsqlTransaction" or "System.Data.IDbTransaction"
            or "Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction" or "Microsoft.EntityFrameworkCore.Storage.RelationalTransaction" =>
            callee.Name is "Commit" or "CommitAsync" or "Rollback" or "RollbackAsync"
                // Savepoints (P1-D.2): a partial rollback behind the executor is not detected at runtime.
                or "Save" or "SaveAsync" or "Release" or "ReleaseAsync" or "CreateSavepoint" or "CreateSavepointAsync"
                or "RollbackToSavepoint" or "RollbackToSavepointAsync" or "ReleaseSavepoint" or "ReleaseSavepointAsync",
        "System.Data.Common.DbConnection" or "Npgsql.NpgsqlConnection" or "System.Data.IDbConnection" =>
            callee.Name is "BeginTransaction" or "BeginTransactionAsync" or "BeginDbTransaction" or "BeginDbTransactionAsync" or "EnlistTransaction",
        "Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade" =>
            callee.Name is "BeginTransaction" or "BeginTransactionAsync" or "CommitTransaction" or "CommitTransactionAsync"
                or "RollbackTransaction" or "RollbackTransactionAsync",
        "Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions" =>
            callee.Name is "BeginTransaction" or "BeginTransactionAsync" or "UseTransaction" or "UseTransactionAsync",
        _ => false,
    };

    /// <summary>
    /// P1-D: one tenant transaction lifecycle. In production code only the two data-plane executors begin, adopt, commit
    /// or roll back transactions — <c>TenantUnitOfWork</c> (tenant) and <c>ControlPlaneTransaction</c> (control plane) —
    /// plus <c>TenantScopeInterceptor</c>, which rolls back an EF-native transaction whose scope could not be applied
    /// (F02). Baseline shrinkage: <c>TenantTransactionExtensions</c> ran its own EF transaction before P1-D and no longer
    /// does; it delegates to the tenant executor.
    /// </summary>
    [Fact]
    public void Only_the_transaction_executors_control_transaction_lifecycles()
    {
        var owners = Assemblies.SelectMany(IlCalls.CallSites)
            .Where(static c => IsTransactionLifecycle(c.Callee))
            .Select(static c => c.OwnerType.FullName!)
            .Distinct().Order(StringComparer.Ordinal).ToList();

        Assert.Equal(
        [
            "DocRelay.BuildingBlocks.Infrastructure.ControlPlane.ControlPlaneTransaction",
            "DocRelay.BuildingBlocks.Infrastructure.Persistence.TenantScopeInterceptor",
            "DocRelay.BuildingBlocks.Infrastructure.Persistence.TenantUnitOfWork",
        ], owners);
        Assert.DoesNotContain("DocRelay.BuildingBlocks.Infrastructure.Persistence.TenantTransactionExtensions", owners); // P1-D baseline shrank
    }

    // ---- Transaction control in SQL text (P1-D.2) ---------------------------------------------------------------------

    /// <summary>Statements that end, replace or partially roll back a transaction, reset the session, or change a forced
    /// limit, at the start of a SQL text or after a semicolon, with upper-case keywords (the convention of this code
    /// base); whatever follows the keyword.</summary>
    private static readonly System.Text.RegularExpressions.Regex TransactionControl = new(
        @"(?:^|;)\s*(?:BEGIN|START\s+TRANSACTION|COMMIT|END|ROLLBACK|ABORT|SAVEPOINT|RELEASE|PREPARE\s+TRANSACTION|RESET\s+ALL|DISCARD|SET\s+ROLE|"
        + @"SET\s+SESSION\s+AUTHORIZATION|SET\s+(?:SESSION\s+|LOCAL\s+)?(?:statement_timeout|idle_in_transaction_session_timeout|transaction_timeout))\b",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The same statements in any letter case. Prose also starts with words such as "Commit" or "Release", so in
    /// this form the whole statement must have the shape of the SQL statement, up to a semicolon or the end of the text.</summary>
    private static readonly System.Text.RegularExpressions.Regex TransactionControlAnyCase = new(
        @"(?:^|;)\s*(?:(?:begin|commit|end|abort|rollback)(?:\s+(?:work|transaction))?(?:\s+and\s+(?:no\s+)?chain)?|start\s+transaction\b[^;]*|"
        + @"prepare\s+transaction\b[^;]*|(?:commit|rollback)\s+prepared\b[^;]*|savepoint\s+\w+|release(?:\s+savepoint)?\s+\w+|"
        + @"rollback(?:\s+(?:work|transaction))?\s+to(?:\s+savepoint)?\s+\w+|reset\s+(?:all|role|session\s+authorization)|discard\s+all|"
        + @"set\s+role\s+\S+|set\s+session\s+authorization\s+\S+)\s*(?:;|$)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>A change of a forced limit anywhere in a text, in any letter case, as a statement or through set_config.</summary>
    private static readonly System.Text.RegularExpressions.Regex ForcedLimitChange = new(
        @"\b(?:set|reset)\s+(?:(?:session|local)\s+)?(?:statement_timeout|idle_in_transaction_session_timeout|transaction_timeout)\b|"
        + @"set_config\s*\(\s*'(?:statement_timeout|idle_in_transaction_session_timeout|transaction_timeout)'",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>What is not a statement of a request: SQL comments, and the body of a dollar-quoted function definition.</summary>
    private static readonly System.Text.RegularExpressions.Regex NotAStatement = new(
        @"/\*.*?\*/|--[^\n]*|\$(\w*)\$.*?\$\1\$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Singleline);

    /// <summary>Where transaction control in SQL text is expected: the two executors' own COMMIT.</summary>
    private static readonly string[] OwnCommit =
    [
        "DocRelay.BuildingBlocks.Infrastructure.ControlPlane.ControlPlaneTransaction",
        "DocRelay.BuildingBlocks.Infrastructure.Persistence.TenantUnitOfWork",
    ];

    /// <summary>The state type the logging source generator writes for a log message: its literals are the names of the
    /// message's fields (the outcome events have a field named "Rollback"), never SQL.</summary>
    private static bool IsGeneratedLogState(Type owner) =>
        owner.GetCustomAttribute<System.CodeDom.Compiler.GeneratedCodeAttribute>()?.Tool == "Microsoft.Extensions.Logging.Generators";

    private static bool IsTransactionControl(string text)
    {
        var sql = NotAStatement.Replace(text, " ");
        return TransactionControl.IsMatch(sql) || TransactionControlAnyCase.IsMatch(sql) || ForcedLimitChange.IsMatch(sql);
    }

    /// <summary>
    /// P1-D.2 (ADR-015 A4.6): the ownership check runs on commit paths only, so SQL that ends or replaces a transaction,
    /// creates a savepoint, resets the session or changes a forced limit must not exist in production code at all. The
    /// only transaction control in SQL text is the executors' own COMMIT. Function bodies of schema definitions (dollar
    /// quoted) and SQL comments are not statements of a request; they are removed before the text is screened.
    /// <para>What the screen cannot see: SQL text that is composed at run time, SQL in an embedded resource (the frozen
    /// migration scripts, which only the Migrator runs), a lower-case statement with options that the shapes above do
    /// not list, and whatever follows a comment marker that stands inside a SQL string literal (the rest of that text
    /// is taken for a comment). It is a guard against the ordinary mistake, not a proof.</para>
    /// </summary>
    [Fact]
    public void No_production_sql_text_controls_a_transaction_or_resets_a_session()
    {
        var offenders = Assemblies.SelectMany(IlCalls.StringLiterals)
            .Where(static l => !IsGeneratedLogState(l.OwnerType) && IsTransactionControl(l.Text))
            .Where(static l => !(l.Text == "COMMIT" && OwnCommit.Contains(l.OwnerType.FullName)))
            .Select(static l => $"{l.Owner}: {l.Text.ReplaceLineEndings(" ")[..Math.Min(60, l.Text.Length)]}")
            .Distinct().Order(StringComparer.Ordinal).ToList();

        Assert.True(offenders.Count == 0, "transaction control in production SQL text:\n" + string.Join("\n", offenders));
        // The executors' COMMIT is found by the same search, so the search itself works.
        Assert.Equal(OwnCommit, Assemblies.SelectMany(IlCalls.StringLiterals).Where(static l => l.Text == "COMMIT")
            .Select(static l => l.OwnerType.FullName!).Distinct().Order(StringComparer.Ordinal));
    }

    /// <summary>The screen recognizes each kind of statement it exists for, and leaves ordinary SQL and prose alone.</summary>
    [Theory]
    [InlineData("ROLLBACK", true)]
    [InlineData("SELECT 1; COMMIT", true)]
    [InlineData("  BEGIN", true)]
    [InlineData("START TRANSACTION ISOLATION LEVEL SERIALIZABLE", true)]
    [InlineData("SAVEPOINT s1", true)]
    [InlineData("ROLLBACK TO SAVEPOINT s1", true)]
    [InlineData("RELEASE SAVEPOINT s1", true)]
    [InlineData("PREPARE TRANSACTION 'x'", true)]
    [InlineData("COMMIT AND CHAIN", true)]
    [InlineData("RESET ALL", true)]
    [InlineData("DISCARD ALL", true)]
    [InlineData("SET ROLE docrelay_migrator", true)]
    [InlineData("SET SESSION AUTHORIZATION DEFAULT", true)]
    [InlineData("SET statement_timeout = 0", true)]
    [InlineData("SET LOCAL transaction_timeout = 0", true)]
    [InlineData("SELECT set_config('app.user_id', $1, true)", false)]
    [InlineData("UPDATE jobs SET status = 'committed' WHERE id = $1", false)]
    [InlineData("SET LOCAL lock_timeout = '5s'", false)]
    [InlineData("Commit refused: the transaction was aborted.", false)]
    [InlineData("SELECT 1", false)]
    [InlineData("rollback", true)]
    [InlineData("select 1; commit", true)]
    [InlineData("Begin Transaction;", true)]
    [InlineData("rollback to savepoint s1", true)]
    [InlineData("start transaction isolation level serializable", true)]
    [InlineData("reset all", true)]
    [InlineData("/* c */ COMMIT", true)]
    [InlineData("-- c\nCOMMIT", true)]
    [InlineData("DO $$ BEGIN PERFORM 1; END $$; COMMIT", true)]
    [InlineData("SELECT set_config('statement_timeout', '0', false)", true)]
    [InlineData("SELECT 1; set local idle_in_transaction_session_timeout = 0", true)]
    [InlineData("RESET transaction_timeout", true)]
    [InlineData("CREATE FUNCTION f() RETURNS trigger AS $$ BEGIN RETURN NEW; END $$ LANGUAGE plpgsql", false)]
    [InlineData("commit construction", false)]
    [InlineData("Rollback failed: the connection was lost.", false)]
    [InlineData("Release the lease before retrying", false)]
    [InlineData("end", true)]
    [InlineData("-c statement_timeout=15000 -c transaction_timeout=60000", false)]
    public void The_transaction_control_screen_recognizes_its_statements(string text, bool expected) =>
        Assert.Equal(expected, IsTransactionControl(text));

    // ---- Role-verified data sources (P1-C) ---------------------------------------------------------------------------

    private const string RoleVerifyingBuilderType = "DocRelay.BuildingBlocks.Infrastructure.Persistence.RoleVerifyingDataSource";

    /// <summary>The provider APIs that create a data source or register its physical-connection initializer.</summary>
    private static bool BuildsDataSource(MethodBase callee) => (callee.DeclaringType?.FullName, callee.Name) switch
    {
        ("Npgsql.NpgsqlDataSourceBuilder" or "Npgsql.NpgsqlSlimDataSourceBuilder", ".ctor" or "UsePhysicalConnectionInitializer") => true,
        ("Npgsql.NpgsqlDataSource", "Create") => callee.IsStatic,
        _ => false,
    };

    /// <summary>
    /// P1-C: one role-verification mechanism. In production code only <c>RoleVerifyingDataSource.Build</c> creates a data
    /// source (so none can exist without the forced settings and the role check), and only the four role-specific
    /// factories call it (so each use carries a reviewed role, check statement and refusal). What this cannot see: a
    /// connection opened from a raw connection string without a data source (the Migrator and design time; reviewed).
    /// </summary>
    [Fact]
    public void Only_the_role_verifying_builder_creates_data_sources_and_only_the_four_factories_use_it()
    {
        var sites = Assemblies.SelectMany(IlCalls.CallSites).ToList();

        var builders = sites.Where(static c => BuildsDataSource(c.Callee))
            .Select(static c => c.Owner)
            .Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.Equal([RoleVerifyingBuilderType + ".Build"], builders);

        // Every call site, not only every owner: a second call inside one factory would be another use.
        var users = sites.Where(static c => c.Callee.DeclaringType?.FullName == RoleVerifyingBuilderType && c.Callee.Name == "Build")
            .Select(static c => c.Owner)
            .Order(StringComparer.Ordinal).ToList();
        Assert.Equal(
        [
            "DocRelay.BuildingBlocks.Infrastructure.ControlPlane.ControlPlaneDataSource.Create",
            "DocRelay.BuildingBlocks.Infrastructure.Jobs.SchedulerDataSource.Create",
            "DocRelay.BuildingBlocks.Infrastructure.Persistence.MailerDataSource.Create", // I01-T04, ADR-015 Amendment A7
            "DocRelay.BuildingBlocks.Infrastructure.Persistence.RuntimeDataSource.Create",
        ], users);
    }

    /// <summary>
    /// P1-D targeted review §6: EF can open a native transaction implicitly (a <c>SaveChanges</c> outside any transaction;
    /// F02 keeps that path for its tests). In production every <c>SaveChanges</c> runs inside an executor: the tenant
    /// callers inside <c>ExecuteInTenantTransactionAsync</c> work (<c>Outbox.EnqueueAsync</c>; <c>OutboxPublishJob</c>, run
    /// only inside <c>CompleteJob</c>'s joined call; the executor's own flush), the Identity callers inside
    /// <c>IControlPlaneTransaction</c> work, and the context overrides. A new caller must be reviewed for that before it is
    /// added here.
    /// </summary>
    [Fact]
    public void Only_reviewed_production_code_calls_SaveChanges()
    {
        var owners = Assemblies.SelectMany(IlCalls.CallSites)
            .Where(static c => c.Callee.Name is "SaveChanges" or "SaveChangesAsync"
                && typeof(DbContext).IsAssignableFrom(c.Callee.DeclaringType))
            .Select(static c => c.OwnerType.FullName!)
            .Distinct().Order(StringComparer.Ordinal).ToList();

        Assert.Equal(
        [
            // N01: the attempt marker, joined to the job command's tenant unit of work (it refuses to run without an active one), and the queued
            // notification, joined to the caller's (the port refuses to run without one).
            "DocRelay.Automation.Infrastructure.Persistence.NotificationDeliveryStore",
            "DocRelay.Automation.Infrastructure.Persistence.NotificationQueueStore",
            // B01-T01: trial provisioning's inserts, inside ExecuteInTenantTransactionAsync work joined to the delivery job's
            // CompleteJob unit of work (it refuses to run without an active one).
            "DocRelay.Billing.Infrastructure.Persistence.BillingStore",
            // B01-T02: the reservation and ledger inserts, inside ExecuteInTenantTransactionAsync work joined to the caller's tenant
            // unit of work (it refuses to run without an active one).
            "DocRelay.Billing.Infrastructure.Quotas.UsageReservations",
            "DocRelay.BuildingBlocks.Infrastructure.ControlPlane.ControlPlaneTransaction",
            // N01 (ADR-016 Amendment A2): a module's job row, inside ExecuteInTenantTransactionAsync work joined to the caller's tenant
            // unit of work (it refuses to run without an active one).
            "DocRelay.BuildingBlocks.Infrastructure.Jobs.JobScheduler",
            "DocRelay.BuildingBlocks.Infrastructure.Jobs.OutboxPublishJob",
            "DocRelay.BuildingBlocks.Infrastructure.Messaging.Outbox",
            "DocRelay.BuildingBlocks.Infrastructure.Persistence.TenantDbContext",
            "DocRelay.BuildingBlocks.Infrastructure.Persistence.TenantUnitOfWork",
            "DocRelay.Identity.Infrastructure.Accounts.IdentityUserStore",
            "DocRelay.Identity.Infrastructure.Verification.VerificationTokenStore",
            // W01 phase B: inside ExecuteInTenantTransactionAsync work of the bootstrap handler's tenant unit of work.
            "DocRelay.Workspaces.Infrastructure.Persistence.WorkspaceStore",
        ], owners);
    }

    /// <summary>P1-D: the Application port of the tenant executor exposes explicit outcomes only (no Begin, Commit or
    /// Rollback that a caller could sequence by hand), and only Application types.</summary>
    [Fact]
    public void The_tenant_executor_port_exposes_explicit_outcomes_only()
    {
        var port = typeof(DocRelay.BuildingBlocks.Application.Transactions.ITenantUnitOfWork);
        var members = port.GetMembers().Select(static m => m.Name).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(["ExecuteAsync", "IsActive", "IsAvailable", "get_IsActive", "get_IsAvailable"], members);
        var execute = port.GetMethod("ExecuteAsync")!;
        Assert.All(execute.GetParameters().Select(static p => p.ParameterType.ToString()).Append(execute.ReturnType.ToString()),
            static t => Assert.DoesNotMatch("EntityFrameworkCore|Npgsql|System.Data", t));
    }

    /// <summary>P1-D targeted review §3: the tenant executor has exactly one lifecycle (<c>ExecuteAsync</c>; the standalone
    /// extension runs the same one), and no test seam: no Begin, Commit, Rollback or Enlist entry point and no fault hook,
    /// of any visibility.</summary>
    [Fact]
    public void The_tenant_executor_has_one_lifecycle_and_no_test_seam()
    {
        var executor = typeof(DocRelay.BuildingBlocks.Infrastructure.Persistence.ITenantRow).Assembly
            .GetType("DocRelay.BuildingBlocks.Infrastructure.Persistence.TenantUnitOfWork", throwOnError: true)!;
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        Assert.DoesNotContain(executor.GetMembers(All), static m => m.Name.Contains("Fault", StringComparison.Ordinal)); // no hook at all
        Assert.DoesNotContain(executor.GetInterfaces(), static i => i == typeof(IAsyncDisposable) || i == typeof(IDisposable));
        // Exactly these non-private members (property accessors included): the lifecycle, the joined and standalone paths
        // of the extension, the stale-flow check of the interceptor, and the read-only state the interceptor needs. A new
        // internal member (a hook, a manual step, a setter) fails here and must be reviewed.
        var members = executor.GetMethods(All).Where(static m => !m.IsPrivate).Select(static m => m.Name)
            .Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["ExecuteAsync", "ExecuteStandaloneAsync", "JoinAsync", "RejectStaleFlow", "get_Current", "get_IsActive", "get_IsAvailable",
            "get_OwnedByCaller"], members);
    }

    /// <summary>
    /// ADR-015 §2: a control-plane transaction acts for a user only in the reviewed Identity use cases, with a
    /// server-established id (IL-based: aliases, method groups or <c>using static</c> cannot hide a call).
    /// </summary>
    [Fact]
    public void Only_reviewed_use_cases_scope_a_control_plane_transaction_to_a_user()
    {
        var callers = Assemblies.SelectMany(IlCalls.CallSites)
            .Where(static c => c.Callee.DeclaringType?.FullName == "DocRelay.BuildingBlocks.Application.Transactions.ControlPlaneTransactionOptions"
                && c.Callee.Name == "ForUser")
            .Select(static c => c.Owner).Distinct().Order(StringComparer.Ordinal).ToList();

        Assert.Equal(
        [
            "DocRelay.Identity.Application.Accounts.Register.RegisterHandler.HandleAsync",
            "DocRelay.Identity.Application.Verification.VerificationReissue.ReissueAsync",
            // W01 (ADR-015 A9 R7, owner decision D-21): exactly the four reviewed Workspaces use cases, each for the verified
            // business subject (WorkspaceActor.BusinessUserId), never a request value.
            "DocRelay.Workspaces.Application.Bootstrap.CreateWorkspaceHandler.CompleteReservationAsync",
            "DocRelay.Workspaces.Application.Bootstrap.WorkspaceBootstrapAuthorizer.AuthorizeAsync",
            "DocRelay.Workspaces.Application.Directory.ListWorkspacesHandler.HandleAsync",
            // W02: the same reviewed read, now also for GetWorkspaceSettings (one private helper for both queries).
            "DocRelay.Workspaces.Application.Workspaces.WorkspaceMemberAuthorizer.DecideAsync",
            // C01 (design §5.3, architect m-13): the Workspaces.Contracts access query for workspace-scoped modules. It takes no
            // user id; the id is the verified business subject of the request.
            "DocRelay.Workspaces.Infrastructure.Access.WorkspaceAccessQuery.FindForCurrentUserAsync",
        ], callers);
    }

    /// <summary>The initial activation (choosing the password) is reachable only from the VerifyEmail use case.</summary>
    [Fact]
    public void Only_verify_email_activates_an_account()
    {
        var callers = Assemblies.SelectMany(IlCalls.CallSites)
            .Where(static c => c.Callee.Name == "ActivateAsync" && c.Callee.DeclaringType?.Namespace == "DocRelay.Identity.Application.Accounts")
            .Select(static c => c.Owner).Distinct().ToList();

        Assert.Equal(["DocRelay.Identity.Application.Accounts.VerifyEmail.VerifyEmailHandler.HandleAsync"], callers);
    }

    /// <summary>
    /// ADR-015 Amendment A5 (T26): consent records are written with an activation or not at all, so only the VerifyEmail
    /// use case reaches the recorder (inside its transaction lambda), and only the recorder adds rows to the consent set.
    /// A later writer (withdrawal, re-acceptance) needs its own review before it is added here.
    /// </summary>
    [Fact]
    public void Only_the_activation_use_case_writes_consent_records()
    {
        var recorders = Assemblies.SelectMany(IlCalls.CallSites)
            .Where(static c => c.Callee.Name == "Record" && c.Callee.DeclaringType?.FullName == "DocRelay.Identity.Application.Accounts.Consent.IConsentRecorder")
            .Select(static c => c.OwnerType.DeclaringType?.FullName ?? c.OwnerType.FullName).Distinct().ToList();
        var writers = Assemblies.SelectMany(IlCalls.CallSites)
            .Where(static c => c.Callee.Name == "get_ConsentRecords")
            .Select(static c => c.OwnerType.FullName).Distinct().ToList();

        Assert.Equal(["DocRelay.Identity.Application.Accounts.VerifyEmail.VerifyEmailHandler"], recorders);
        Assert.Equal(["DocRelay.Identity.Infrastructure.Consent.ConsentRecorder"], writers);
    }

    /// <summary>
    /// The token-store lock contract (owner's final review §6): only the reviewed use cases read or write verification
    /// token state, and each of them locks the account first (pinned by the ordered statement shapes of
    /// <c>GeneratedSqlTests</c>). A new caller must be reviewed for transaction and lock order before it is added here.
    /// </summary>
    [Fact]
    public void Only_reviewed_use_cases_use_the_verification_token_store()
    {
        string[] Callers(string type, params string[] methods) => Assemblies.SelectMany(IlCalls.CallSites)
            .Where(c => c.Callee.DeclaringType?.FullName == type && methods.Contains(c.Callee.Name))
            .Select(static c => c.Owner).Distinct().Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(
        [
            "DocRelay.Identity.Application.Accounts.VerifyEmail.VerifyEmailHandler.HandleAsync",
            "DocRelay.Identity.Application.Verification.VerificationIssuer.IssueIfAllowedAsync",
        ], Callers("DocRelay.Identity.Application.Verification.IVerificationTokenStore", "ReadForUpdateAsync", "SaveAsync"));
        Assert.Equal(
        [
            "DocRelay.Identity.Application.Accounts.Register.RegisterHandler.HandleAsync",
            "DocRelay.Identity.Application.Verification.VerificationReissue.ReissueAsync",
        ], Callers("DocRelay.Identity.Application.Verification.VerificationIssuer", "IssueIfAllowedAsync"));
    }

    /// <summary>Every module model agrees with its migration snapshot (no hidden pending change for the next migration).</summary>
    [Fact]
    public void Module_models_have_no_pending_changes_against_their_migrations()
    {
        var pending = Assemblies.SelectMany(static a => a.GetTypes())
            .Where(static t => !t.IsAbstract && t.GetInterfaces().Any(static i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDesignTimeDbContextFactory<>)))
            .Select(static f => (DbContext)f.GetMethod("CreateDbContext")!.Invoke(Activator.CreateInstance(f, nonPublic: true), [Array.Empty<string>()])!)
            .Where(static c => { using (c) { return c.Database.HasPendingModelChanges(); } })
            .Select(static c => c.GetType().Name)
            .ToList();

        Assert.True(pending.Count == 0, "pending model changes: " + string.Join(", ", pending));
    }

    [Fact]
    public void The_raw_sql_scan_detects_known_call_sites()
    {
        // Negative control of the scanner itself: known statements in a state machine, a lambda and a constructor call.
        var sites = RawSqlSites().Select(static s => (s.Owner, s.Api)).ToHashSet();
        Assert.Contains(("DocRelay.Identity.Infrastructure.Verification.DatabaseVerificationClock.UtcNowAsync", "SqlQuery"), sites);
        Assert.Contains(("DocRelay.Identity.Infrastructure.Verification.VerificationTokenStore.ReadForUpdateAsync", "FromSql"), sites);
        Assert.Contains(("DocRelay.BuildingBlocks.Infrastructure.ControlPlane.ControlPlaneTransaction.BeginAsync", "new Npgsql.NpgsqlCommand"), sites);
    }

    [Fact]
    public void Every_inventory_entry_documents_owner_rationale_privileges_constraints_and_evidence() =>
        Assert.All(Inventory(), static e => Assert.True(e.Documented, $"{e.Id} has an empty column"));

    private sealed record InventoryEntry(string Id, string Member, string Api, int Sites, bool Documented);

    private static IEnumerable<InventoryEntry> Inventory()
    {
        var path = Path.Combine(Root, "docs", "development", "RAW_SQL_INVENTORY.md");
        foreach (var line in File.ReadLines(path).Where(static l => l.StartsWith("| RS-", StringComparison.Ordinal)))
        {
            var cells = line.Trim('|').Split('|').Select(static c => c.Trim().Trim('`')).ToArray();
            // | ID | Status | Owner | Member | API | Sites | Operation | Rationale | Privileges | Security constraints | Evidence |
            Assert.True(cells.Length == 11, $"malformed inventory row: {line}");
            yield return new InventoryEntry(cells[0], cells[3], cells[4], int.Parse(cells[5], System.Globalization.CultureInfo.InvariantCulture),
                cells.All(static c => c.Length > 0));
        }
    }

    private static IEnumerable<(string Owner, string Api)> RawSqlSites() =>
        Assemblies.SelectMany(IlCalls.CallSites)
            .Where(static c => !typeof(Migration).IsAssignableFrom(c.OwnerType))
            .Select(static c => (c.Owner, Api: RawSqlApi(c.Callee)))
            .Where(static s => s.Api is not null)
            .Select(static s => (s.Owner, s.Api!));

    private static string? RawSqlApi(MethodBase callee) => (callee.DeclaringType?.FullName, callee.Name) switch
    {
        ("Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions", var n) when n.StartsWith("ExecuteSql", StringComparison.Ordinal) => "ExecuteSql",
        ("Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions", var n) when n.StartsWith("SqlQuery", StringComparison.Ordinal) => "SqlQuery",
        ("Microsoft.EntityFrameworkCore.RelationalQueryableExtensions", var n) when n.StartsWith("FromSql", StringComparison.Ordinal) => "FromSql",
        ("Npgsql.NpgsqlCommand" or "Npgsql.NpgsqlBatch" or "Npgsql.NpgsqlBatchCommand", ".ctor") => "new " + callee.DeclaringType!.FullName,
        ("Npgsql.NpgsqlConnection" or "Npgsql.NpgsqlDataSource" or "System.Data.Common.DbConnection" or "System.Data.Common.DbDataSource",
            "CreateCommand" or "CreateBatch") => callee.DeclaringType!.Name + "." + callee.Name,
        ("System.Data.Common.DbCommand" or "Npgsql.NpgsqlCommand" or "System.Data.IDbCommand"
            or "System.Data.Common.DbBatchCommand" or "Npgsql.NpgsqlBatchCommand", "set_CommandText") => "CommandText",
        ("System.Data.IDbConnection", "CreateCommand") => "IDbConnection.CreateCommand",
        ("Npgsql.NpgsqlConnection", "BeginBinaryImport" or "BeginBinaryImportAsync" or "BeginBinaryExport" or "BeginBinaryExportAsync"
            or "BeginTextImport" or "BeginTextImportAsync" or "BeginTextExport" or "BeginTextExportAsync"
            or "BeginRawBinaryCopy" or "BeginRawBinaryCopyAsync") => "COPY",
        _ => null,
    };

    // ---- Migrations ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Merged migrations that still render SQL through mutable C# helpers (audit H7). Empty since P1-A froze the SQL of the
    /// twelve initial schemas, the messaging schema and the workspace registry into hash-pinned scripts; it stays empty: a
    /// new migration ships its SQL as scripts.
    /// </summary>
    private static readonly HashSet<string> MigrationHelperBaseline = new(StringComparer.Ordinal);

    [Fact]
    public void Migrations_call_no_mutable_sql_helpers()
    {
        var migrations = Assemblies.SelectMany(static a => a.GetTypes())
            .Where(static t => !t.IsAbstract && typeof(Migration).IsAssignableFrom(t)).ToList();
        Assert.Contains(migrations, static m => m.Name == "IdentityAccounts");

        var calls = Assemblies.SelectMany(IlCalls.CallSites)
            .Where(c => migrations.Contains(c.OwnerType)
                && c.Callee.DeclaringType is { } d && d.Assembly.GetName().Name!.StartsWith("DocRelay.", StringComparison.Ordinal)
                && d != c.OwnerType && !d.Name.StartsWith('<')) // compiler-generated closures: their bodies are scanned as the migration's
            .ToList();
        var violations = calls
            .Where(static c => c.Callee.DeclaringType!.FullName != "DocRelay.BuildingBlocks.Infrastructure.Persistence.MigrationScripts")
            .Where(c => !MigrationHelperBaseline.Contains(c.OwnerType.FullName!))
            .Select(static c => $"{c.Owner} -> {c.Callee.DeclaringType!.Name}.{c.Callee.Name}")
            .Distinct()
            .ToList();

        Assert.True(violations.Count == 0, "migrations calling mutable helpers:\n" + string.Join("\n", violations));
        Assert.Empty(MigrationHelperBaseline); // P1-A: the baseline shrank to nothing
        // The 15 migrations that were merged when the helpers were retired all load scripts: the scan sees them. A later
        // migration without SQL of its own need not load one, so this is a lower bound.
        Assert.True(migrations.Count(m => calls.Any(c => c.OwnerType == m && c.Callee.Name == "Load")) >= 15);
        Assert.Contains(calls, static c => c.OwnerType.Name == "IdentityAccounts" && c.Callee.Name == "Load"); // scan sees the scripts
    }

    // ---- New modules follow the Identity layout ------------------------------------------------------------------------

    [Fact]
    public void Domain_and_application_types_carry_no_persistence_or_framework_types_in_their_signatures()
    {
        var forbidden = new[] { "Microsoft.EntityFrameworkCore", "Npgsql", "Microsoft.AspNetCore", "FluentValidation", "System.Data" };
        var violations = Assemblies
            .Where(static a => DependencyRules.Classify(a.GetName().Name!) is { Kind: ProjectKind.Module, Layer: Layer.Domain or Layer.Application })
            .SelectMany(static a => a.GetTypes())
            .SelectMany(static t => t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .SelectMany(Signature).Select(s => (Type: t, Signature: s)))
            .Where(x => forbidden.Any(f => x.Signature.Namespace?.StartsWith(f, StringComparison.Ordinal) == true))
            .Select(static x => $"{x.Type.FullName} uses {x.Signature.FullName}")
            .Distinct()
            .ToList();

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    private static IEnumerable<Type> Signature(MemberInfo member) => (member switch
    {
        MethodBase m => m.GetParameters().Select(static p => p.ParameterType).Append((m as MethodInfo)?.ReturnType ?? typeof(void)),
        PropertyInfo p => [p.PropertyType],
        FieldInfo f => [f.FieldType],
        _ => [],
    }).SelectMany(Flatten);

    private static IEnumerable<Type> Flatten(Type type) =>
        type.HasElementType ? Flatten(type.GetElementType()!)
        : type.IsGenericType ? new[] { type }.Concat(type.GetGenericArguments().SelectMany(Flatten))
        : [type];
}
