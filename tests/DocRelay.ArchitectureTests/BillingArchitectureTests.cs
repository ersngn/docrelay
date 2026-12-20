using System.Reflection;
using System.Text.RegularExpressions;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// B01-T01 guardrails (design §5.1, §9 AR-1..AR-3; invariant I-B7; ADR-019 §2.1(4), §2.5.1, §2.5.5, §2.5.6) read from source and
/// compiled assemblies. The module-cycle rule itself (AR-3) is the solution-wide <c>DependencyRules.FindModuleCycles</c> check,
/// which stays green: Billing references Workspaces.Contracts and Workspaces references no Billing assembly (ARCH-E5).
/// </summary>
public sealed partial class BillingArchitectureTests
{
    private static readonly List<Assembly> Assemblies = IlCalls.DocRelayAssemblies();

    private static List<Assembly> Billing => Assemblies.Where(static a => a.GetName().Name!.StartsWith("DocRelay.Billing.", StringComparison.Ordinal)).ToList();

    [GeneratedRegex(@"\bworkspace\.(workspaces|memberships|settings|creation_requests)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WorkspaceTable();

    /// <summary>
    /// AR-1: no Billing runtime source names a Workspaces table. Migrations are excluded: their reviewed foreign keys reference
    /// the registry (ADR-015 §1) and are pinned by the catalog expectation; no migration reads Workspaces data.
    /// </summary>
    [Fact]
    public void AR_1_no_billing_runtime_source_names_a_workspaces_table()
    {
        var root = Path.Combine(ProjectGraph.FindRepositoryRoot(), "src", "Modules", "Billing");
        var offenders = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(static f => !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(static f => WorkspaceTable().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(root, f))
            .ToList();
        Assert.Empty(offenders);
        Assert.Matches(WorkspaceTable(), "FROM workspace.memberships m"); // the probe is live
    }

    /// <summary>
    /// AR-2 (ADR-019 §2.5.1, §2.5.6): no Billing type implements a Workspaces interface, and the only Billing types that take a
    /// Workspaces port are the provisioning consumer (the billing profile) and the read authorizer (the access query).
    /// </summary>
    [Fact]
    public void AR_2_billing_implements_no_workspaces_port_and_only_the_consumer_and_authorizer_use_one()
    {
        var types = Billing.SelectMany(static a => a.GetTypes()).ToList();
        Assert.DoesNotContain(types, static t => t.GetInterfaces().Any(static i => i.Assembly.GetName().Name!.StartsWith("DocRelay.Workspaces.", StringComparison.Ordinal)));

        var users = types
            .Where(static t => t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .SelectMany(static c => c.GetParameters())
                .Any(static p => p.ParameterType.Assembly.GetName().Name!.StartsWith("DocRelay.Workspaces.", StringComparison.Ordinal)))
            .Select(static t => t.FullName!)
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(
        [
            "DocRelay.Billing.Application.Subscriptions.BillingReadAuthorizer",
            "DocRelay.Billing.Application.Trials.TrialProvisioningHandler",
        ], users);

        // Billing references only the Workspaces Contracts assembly, never another Workspaces layer.
        Assert.All(Billing.SelectMany(static a => a.GetReferencedAssemblies()).Where(static r => r.Name!.StartsWith("DocRelay.Workspaces.", StringComparison.Ordinal)),
            static r => Assert.Equal("DocRelay.Workspaces.Contracts", r.Name));
    }

    /// <summary>
    /// ADR-019 §2.5.1 and §2.5.5: the billing profile port is implemented only by Workspaces, and the Billing context overrides no
    /// <c>SaveChanges*</c>.
    /// </summary>
    [Fact]
    public void AR_2_the_profile_port_is_implemented_only_by_workspaces_and_the_billing_context_overrides_no_save()
    {
        var port = Assemblies.Single(static a => a.GetName().Name == "DocRelay.Workspaces.Contracts").GetType("DocRelay.Workspaces.Contracts.IWorkspaceBillingProfileQuery", throwOnError: true)!;
        var implementations = Assemblies.SelectMany(static a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && port.IsAssignableFrom(t))
            .Select(static t => $"{t.Assembly.GetName().Name}:{t.Name}")
            .ToList();
        Assert.Equal(["DocRelay.Workspaces.Infrastructure:WorkspaceBillingProfileQuery"], implementations);

        // B01-T02: the quota port is implemented only by Billing (ADR-019 §2.5.1).
        var quota = typeof(DocRelay.Billing.Contracts.IUsageReservations);
        Assert.Equal(["DocRelay.Billing.Infrastructure:UsageReservations"], Assemblies.SelectMany(static a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && quota.IsAssignableFrom(t))
            .Select(static t => $"{t.Assembly.GetName().Name}:{t.Name}"));

        var context = Billing.Single(static a => a.GetName().Name == "DocRelay.Billing.Infrastructure")
            .GetType("DocRelay.Billing.Infrastructure.Persistence.BillingDbContext", throwOnError: true)!;
        Assert.DoesNotContain(context.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly),
            static m => m.Name.StartsWith("SaveChanges", StringComparison.Ordinal));
    }
}
