using System.Reflection;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// W02 guardrails read from compiled assemblies (design W02.md §8 ARC-W; ADR-023 decisions 2 and 7). Module boundaries and the
/// raw-SQL inventory are covered by the solution-wide tests.
/// </summary>
public sealed class WorkspaceSettingsArchitectureTests
{
    private static readonly List<Assembly> Assemblies = IlCalls.DocRelayAssemblies();

    private static readonly string[] SettingsWords = ["Settings", "TimeZone", "Locale", "AccessPolicy", "Reminder", "Retention"];

    /// <summary>
    /// ADR-023 decision 2 (OD-W02-2): Workspaces never references Automation. Where N02's validation port is declared and
    /// implemented is open: ADR-019 §2.5.1 lets only the declaring module implement it (ADR019-T01 OD-4).
    /// </summary>
    [Fact]
    public void ARC_W_workspaces_never_references_automation()
    {
        var workspaces = Assemblies.Where(static a => a.GetName().Name!.StartsWith("DocRelay.Workspaces.", StringComparison.Ordinal)).ToList();
        Assert.Equal(5, workspaces.Count);
        foreach (var assembly in workspaces)
        {
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), static r => r.Name!.StartsWith("DocRelay.Automation.", StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// ADR-023 decision 7 (criterion 2): no Workspaces Contracts type exposes workspace settings, time zone or locale, so no other
    /// module can read them after a request is created. A future creation-time port changes this test by review.
    /// </summary>
    [Fact]
    public void ARC_W_no_workspaces_contract_exposes_settings_time_zone_or_locale()
    {
        var contracts = Assemblies.Single(static a => a.GetName().Name == "DocRelay.Workspaces.Contracts");
        var exposed = contracts.GetExportedTypes()
            .SelectMany(static t => new[] { t.Name }.Concat(t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Select(m => $"{t.Name}.{m.Name}")))
            .Where(static name => SettingsWords.Any(word => name.Contains(word, StringComparison.Ordinal)))
            .ToList();
        Assert.Empty(exposed);
    }
}
