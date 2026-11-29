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

    // Matches set_config('app.workspace_id' and the TenantSql.WorkspaceSetting constant used in a set_config call.
    [GeneratedRegex(@"set_config\s*\(\s*'(?:app\.workspace_id|""\s*\+\s*TenantSql\.WorkspaceSetting)", RegexOptions.IgnoreCase)]
    private static partial Regex WorkspaceSettingWrite();
}
