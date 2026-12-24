using System.Reflection;
using DocRelay.ArchitectureTests.ModuleRules;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// M42, before N01's checker goes: on this commit its closure (<see cref="PortClosure"/>, reflection) and the new one (<see cref="PortRules"/>, metadata) hold the same types for every implementation of a port. The next commit deletes
/// the old checker together with this test; the raw output stands in <c>docs/evidence/ADR019-T01.md</c>.
/// </summary>
public sealed class PortClosureComparisonTests(ProductionCode production, ITestOutputHelper output)
{
    [Fact]
    public void M42_the_old_and_the_new_closure_are_equal()
    {
        var assemblies = IlCalls.DocRelayAssemblies().ToDictionary(static a => a.GetName().Name!, StringComparer.Ordinal);
        var implementations = PortRules.Implementations(production.Solution).OrderBy(static i => i.FullName, StringComparer.Ordinal).ToList();
        Assert.Equal(9, implementations.Count);
        var differences = new List<string>();
        output.WriteLine($"configuration {RegistryRules.Configuration}");
        foreach (var implementation in implementations)
        {
            var module = implementation.Assembly.Name[..(implementation.Assembly.Name.LastIndexOf('.') + 1)];
            bool InModule(Type t) => t.Assembly.GetName().Name!.StartsWith(module, StringComparison.Ordinal);
            var before = PortClosure.Of(assemblies[implementation.Assembly.Name].GetType(implementation.FullName, throwOnError: true)!, InModule).Select(static t => $"{t.Assembly.GetName().Name}|{t.FullName}").ToHashSet(StringComparer.Ordinal);
            var after = PortRules.Closure(production.Solution, implementation).Select(static t => $"{t.Assembly.Name}|{t.FullName}").ToHashSet(StringComparer.Ordinal);
            var (missing, added) = (before.Except(after).ToList(), after.Except(before).ToList());
            output.WriteLine($"{implementation.FullName}: old {before.Count}, new {after.Count}, missing {missing.Count}, added {added.Count}");
            differences.AddRange(missing.Select(t => $"{implementation}: missing {t}").Concat(added.Select(t => $"{implementation}: added {t}")));
        }

        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
    }

    [Fact]
    public void M42_the_old_checker_finds_the_places_that_the_new_one_finds()
    {
        var assemblies = IlCalls.DocRelayAssemblies().ToDictionary(static a => a.GetName().Name!, StringComparer.Ordinal);
        foreach (var implementation in PortRules.Implementations(production.Solution).OrderBy(static i => i.FullName, StringComparer.Ordinal))
        {
            var module = implementation.Assembly.Name[..(implementation.Assembly.Name.LastIndexOf('.') + 1)];
            var type = assemblies[implementation.Assembly.Name].GetType(implementation.FullName, throwOnError: true)!;
            var before = PortClosure.Violations(type, t => t.Assembly.GetName().Name!.StartsWith(module, StringComparison.Ordinal)).Where(static v => v.Contains("invokes through", StringComparison.Ordinal) || v.Contains("locates services", StringComparison.Ordinal) || v.Contains("binds or builds", StringComparison.Ordinal)).ToList();
            var after = PortRules.Violations(production.Solution, implementation, new PortLimits()).Where(static v => v.Contains("invokes through", StringComparison.Ordinal) || v.Contains("locates services", StringComparison.Ordinal) || v.Contains("binds or builds", StringComparison.Ordinal)).ToList();
            output.WriteLine($"{implementation.FullName}: old [{string.Join("; ", before)}], new [{string.Join("; ", after)}]");
            Assert.Equal(before.Count, after.Count);
        }
    }
}
