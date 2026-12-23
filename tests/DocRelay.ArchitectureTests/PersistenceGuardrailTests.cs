using System.Text.RegularExpressions;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// Source-level guardrails for ADR-013 that compiled-reference rules cannot see. Each pattern needs a
/// reviewed ADR change before it may appear in production code.
/// </summary>
public sealed partial class PersistenceGuardrailTests
{
    private readonly string _root = ProjectGraph.FindRepositoryRoot();

    [Theory]
    [InlineData("EnableRetryOnFailure", "provider retries stay disabled (ADR-013)")]
    [InlineData("ExecutionStrategy(", "custom execution strategies stay disabled until a retry design is approved (ADR-013)")]
    [InlineData("AddDbContextPool", "tenant contexts bind the workspace scope per instance and must not be pooled (ADR-013)")]
    [InlineData("AddPooledDbContextFactory", "tenant contexts bind the workspace scope per instance and must not be pooled (ADR-013)")]
    [InlineData("EnableSensitiveDataLogging", "it would write every parameter value, addresses and payloads included, to the log (N01 INV-5, standards §13)")]
    public void Production_code_does_not_use(string pattern, string reason)
    {
        var offenders = SourceFiles()
            .Where(f => File.ReadAllText(f).Contains(pattern, StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(_root, f))
            .ToList();

        Assert.True(offenders.Count == 0, $"'{pattern}' found ({reason}): {string.Join(", ", offenders)}");
    }

    [Fact]
    public void Only_the_tenant_interceptor_sets_the_workspace_setting()
    {
        var offenders = SourceFiles()
            .Where(f => WorkspaceSettingWrite().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(_root, f).Replace('\\', '/'))
            .Where(f => !f.EndsWith("BuildingBlocks/Infrastructure/Persistence/TenantScopeInterceptor.cs", StringComparison.Ordinal))
            .ToList();

        Assert.True(offenders.Count == 0, "set_config('app.workspace_id', …) outside TenantScopeInterceptor: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// ADR-013 decision 3 / ADR-014 decision 1: the workspace scope is entered only by the pipeline's
    /// AuthorizationBehavior, right after an authorizer verified the caller for that exact workspace.
    /// </summary>
    [Fact]
    public void Only_the_authorization_behavior_enters_a_workspace_scope()
    {
        var offenders = SourceFiles()
            .Where(f => ScopeEnter().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(_root, f).Replace('\\', '/'))
            .Where(f => !f.EndsWith("BuildingBlocks/Application/Security/Authorization.cs", StringComparison.Ordinal)
                && !f.EndsWith("BuildingBlocks/Application/Tenancy/WorkspaceScope.cs", StringComparison.Ordinal))
            .ToList();

        Assert.True(offenders.Count == 0, "WorkspaceScope.Enter(…) outside AuthorizationBehavior: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// ADR-015 A4.6 (P1-D.2): the ownership token setting is named only in <c>TransactionOwnership</c>, and only the two
    /// executors, the tenant interceptor and the outcome classifier use that type. Work inside a transaction never reads,
    /// writes or copies the token; the check does not defend against code that does so on purpose, and this keeps it
    /// from happening by accident.
    /// </summary>
    [Fact]
    public void Only_the_executors_and_the_tenant_interceptor_use_the_ownership_token()
    {
        var literal = Sources().Where(static s => s.Text.Contains("transaction_owner", StringComparison.OrdinalIgnoreCase)).Select(static s => s.Path).ToList();
        var users = Sources().Where(static s => s.Text.Contains("TransactionOwnership.", StringComparison.Ordinal)).Select(static s => s.Path)
            .Order(StringComparer.Ordinal).ToList();

        Assert.Equal(["src/BuildingBlocks/Infrastructure/Persistence/TransactionOwnership.cs"], literal);
        Assert.Equal(OwnershipTokenUsers, users);
    }

    private static readonly string[] OwnershipTokenUsers =
    [
        "src/BuildingBlocks/Infrastructure/ControlPlane/ControlPlaneTransaction.cs",
        "src/BuildingBlocks/Infrastructure/Persistence/TenantScopeInterceptor.cs",
        "src/BuildingBlocks/Infrastructure/Persistence/TenantTransaction.cs",
        "src/BuildingBlocks/Infrastructure/Persistence/TenantUnitOfWorkImpl.cs",
        "src/BuildingBlocks/Infrastructure/Persistence/TransactionOutcomeClassifier.cs",
    ];

    /// <summary>
    /// ADR-015 §2 (I01-T01): <c>app.user_id</c> is set transaction-locally, with a bind parameter, only at the start of a
    /// control-plane transaction by the executor (<c>ControlPlaneTransaction</c>).
    /// </summary>
    [Fact]
    public void Only_the_control_plane_transaction_executor_sets_the_user_setting()
    {
        var offenders = Sources()
            .Where(s => UserSettingWrite().IsMatch(s.Text))
            .Select(s => s.Path)
            .ToList();

        Assert.Equal(["src/BuildingBlocks/Infrastructure/ControlPlane/ControlPlaneTransaction.cs"], offenders);
    }

    /// <summary>
    /// ADR-015 §2: a control-plane transaction acts for a user only with a server-established id, and only in the
    /// reviewed Identity use cases (registration's server-generated id; the reissue's server-side lookup or fresh id).
    /// I02/W01 add their call sites by review.
    /// </summary>
    [Fact]
    public void Only_reviewed_use_cases_scope_a_control_plane_transaction_to_a_user()
    {
        var offenders = Sources()
            .Where(s => s.Text.Contains("ControlPlaneTransactionOptions.ForUser(", StringComparison.Ordinal))
            .Select(s => s.Path)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(
        [
            "src/Modules/Identity/DocRelay.Identity.Application/Accounts/Register/RegisterHandler.cs",
            "src/Modules/Identity/DocRelay.Identity.Application/Verification/VerificationReissue.cs",
            "src/Modules/Workspaces/DocRelay.Workspaces.Application/Bootstrap/CreateWorkspaceHandler.cs",
            "src/Modules/Workspaces/DocRelay.Workspaces.Application/Bootstrap/WorkspaceBootstrapAuthorizer.cs",
            "src/Modules/Workspaces/DocRelay.Workspaces.Application/Directory/ListWorkspacesQuery.cs",
            "src/Modules/Workspaces/DocRelay.Workspaces.Application/Workspaces/GetWorkspaceQuery.cs",
            "src/Modules/Workspaces/DocRelay.Workspaces.Infrastructure/Access/WorkspaceAccess.cs", // C01 (ARCH-05)
        ], offenders);
    }

    /// <summary>Only the control-plane transaction executor opens raw <c>docrelay_control</c> connections.</summary>
    [Fact]
    public void Only_the_control_plane_transaction_executor_opens_raw_control_connections()
    {
        var offenders = Sources()
            .Where(s => s.Text.Contains("ControlPlaneDataSource", StringComparison.Ordinal) && s.Text.Contains("OpenConnection", StringComparison.Ordinal))
            .Select(s => s.Path)
            .ToList();

        Assert.Equal(["src/BuildingBlocks/Infrastructure/ControlPlane/ControlPlaneTransaction.cs"], offenders);
    }

    /// <summary>
    /// P1-D.2 (TC-12): the Migrator never builds a role-verified data source and never names their limits, so no forced
    /// time limit applies to a migration. It opens its connections from its own connection string, as configured.
    /// </summary>
    [Fact]
    public void The_migrator_never_uses_the_role_verified_data_sources_or_their_limits()
    {
        string[] forbidden =
        [
            "RoleVerifyingDataSource", "RuntimeDataSource", "ControlPlaneDataSource", "SchedulerDataSource", "DataSourceLimits",
            "HostDatabaseLimits", "statement_timeout", "transaction_timeout", "CommandTimeout",
            "AddDocRelayPersistence", "AddDocRelayControlPlane", "AddDocRelayJobRuntime", "AddDocRelayMessaging",
        ];
        var migrator = Sources().Where(s => s.Path.StartsWith("src/Hosts/DocRelay.Migrator/", StringComparison.Ordinal)).ToList();

        Assert.NotEmpty(migrator); // otherwise the check would prove nothing
        Assert.Empty(migrator.Where(s => forbidden.Any(f => s.Text.Contains(f, StringComparison.Ordinal))).Select(s => s.Path));
        // The negative control of the check itself: the hosts that do use them are found by the same search.
        Assert.Contains(Sources(), s => s.Path == "src/Hosts/DocRelay.Worker/WorkerHost.cs" && forbidden.Any(f => s.Text.Contains(f, StringComparison.Ordinal)));
    }

    private IEnumerable<(string Path, string Text)> Sources() =>
        SourceFiles().Select(f => (Path.GetRelativePath(_root, f).Replace('\\', '/'), File.ReadAllText(f)));

    /// <summary>ADR-014 F04 amendment U15: only the unit of work opens raw runtime connections (no raw ADO beside EF).</summary>
    [Fact]
    public void Only_the_tenant_unit_of_work_opens_raw_runtime_connections()
    {
        var offenders = Sources()
            .Where(s => s.Text.Contains("RuntimeDataSource", StringComparison.Ordinal) && s.Text.Contains("OpenConnection", StringComparison.Ordinal))
            .Select(s => s.Path)
            .Where(p => !p.EndsWith("BuildingBlocks/Infrastructure/Persistence/TenantUnitOfWorkImpl.cs", StringComparison.Ordinal))
            .ToList();

        Assert.True(offenders.Count == 0, "raw runtime connections outside TenantUnitOfWork: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// U15: no external I/O dependency in production code yet (F04 ships DB-only job types). Provider adapters
    /// (I01-T04, N01) must be added to a reviewed allowlist and may only run in the worker orchestrator.
    /// </summary>
    [Fact]
    public void No_http_client_in_production_code_yet()
    {
        var offenders = Sources().Where(s => s.Text.Contains("HttpClient", StringComparison.Ordinal)).Select(s => s.Path).ToList();

        Assert.True(offenders.Count == 0, "HttpClient found: " + string.Join(", ", offenders));
    }

    /// <summary>ADR-016 §5 / Q26: the System actor exists only in trusted worker infrastructure.</summary>
    [Fact]
    public void System_actor_is_confined_to_worker_infrastructure()
    {
        var systemAudience = Sources().Where(s => s.Text.Contains("ActorAudience.System", StringComparison.Ordinal)).Select(s => s.Path).ToList();
        var construction = Sources().Where(s => s.Text.Contains("new WorkerSystemActor(", StringComparison.Ordinal)).Select(s => s.Path).ToList();
        var jobRuntime = Sources().Where(s => s.Text.Contains("AddDocRelayJobRuntime(", StringComparison.Ordinal)).Select(s => s.Path).ToList();

        Assert.Equal(["src/BuildingBlocks/Infrastructure/Jobs/JobCommands.cs"], systemAudience);
        Assert.Equal(["src/BuildingBlocks/Infrastructure/Jobs/JobOrchestrator.cs"], construction);
        Assert.Equal(["src/BuildingBlocks/Infrastructure/Jobs/JobOrchestrator.cs", "src/Hosts/DocRelay.Worker/WorkerHost.cs"], jobRuntime.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Sources(), s => s.Path.StartsWith("src/Hosts/DocRelay.Api/", StringComparison.Ordinal) && s.Text.Contains("JobRuntime", StringComparison.Ordinal));
    }

    [Fact]
    public void Guardrail_scanner_sees_production_sources()
    {
        Assert.Contains(SourceFiles(), f => f.EndsWith("TenantScopeInterceptor.cs", StringComparison.Ordinal));
        Assert.Contains(SourceFiles(), f => f.EndsWith("Authorization.cs", StringComparison.Ordinal) && ScopeEnter().IsMatch(File.ReadAllText(f)));
    }

    private IEnumerable<string> SourceFiles()
    {
        var separator = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(Path.Combine(_root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
                && !f.Contains($"{separator}obj{separator}", StringComparison.Ordinal));
    }

    // Matches ".Enter(" (any receiver) — WorkspaceScope is the only type with an Enter method in src/.
    [GeneratedRegex(@"\.Enter\s*\(")]
    private static partial Regex ScopeEnter();

    [GeneratedRegex(@"set_config\s*\(\s*'app\.user_id'", RegexOptions.IgnoreCase)]
    private static partial Regex UserSettingWrite();

    // Matches set_config('app.workspace_id' and the TenantSql.WorkspaceSetting constant used in a set_config call.
    [GeneratedRegex(@"set_config\s*\(\s*'(?:app\.workspace_id|""\s*\+\s*TenantSql\.WorkspaceSetting)", RegexOptions.IgnoreCase)]
    private static partial Regex WorkspaceSettingWrite();
}
