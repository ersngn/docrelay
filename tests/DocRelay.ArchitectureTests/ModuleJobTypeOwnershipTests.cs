using System.Reflection;
using DocRelay.BuildingBlocks.Application.Jobs;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// ADR-019 Amendment A1 (N01 design Appendix A.2, matrix T35): a module schedules only its own jobs. A declaration
/// (<see cref="ModuleJobType"/>) is never visible outside its module, and no other DocRelay assembly uses the type that holds it.
/// ADR019-T01 takes this check over. No module declares a job type yet (N01 PR 1); the fixtures below are the negative controls.
/// </summary>
public sealed class ModuleJobTypeOwnershipTests
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private static readonly string[] Infrastructure = ["DocRelay.BuildingBlocks.Application", "DocRelay.BuildingBlocks.Infrastructure"];

    [Fact]
    public void Every_job_declaration_is_internal_to_the_module_that_declares_it()
    {
        var exposed = IlCalls.DocRelayAssemblies().Where(static a => !Infrastructure.Contains(a.GetName().Name)).SelectMany(static a => a.GetTypes())
            .SelectMany(ExposedDeclarations).ToList();

        Assert.True(exposed.Count == 0, "job declarations visible outside their module: " + string.Join(", ", exposed));
    }

    [Fact]
    public void A_job_declaration_is_constructed_only_in_a_modules_application_or_infrastructure_layer()
    {
        var foreign = IlCalls.DocRelayAssemblies().Where(static a => !Infrastructure.Contains(a.GetName().Name))
            .SelectMany(IlCalls.CallSites)
            .Where(static c => c.Callee.DeclaringType == typeof(ModuleJobType) && c.Callee is ConstructorInfo)
            .Where(static c => !c.OwnerType.Assembly.GetName().Name!.EndsWith(".Infrastructure", StringComparison.Ordinal)
                && !c.OwnerType.Assembly.GetName().Name!.EndsWith(".Application", StringComparison.Ordinal))
            .Select(static c => c.Owner).ToList();

        Assert.True(foreign.Count == 0, "job declarations outside a module's own layers: " + string.Join(", ", foreign));
    }

    /// <summary><c>internal</c> protects a declaration only while no assembly opens its internals to another module or to a host.</summary>
    [Fact]
    public void No_production_assembly_opens_its_internals_outside_its_own_module()
    {
        var opened = IlCalls.DocRelayAssemblies().SelectMany(static a => FriendsOutsideTheModule(a.GetName().Name!,
            a.GetCustomAttributes<System.Runtime.CompilerServices.InternalsVisibleToAttribute>().Select(static f => f.AssemblyName))).ToList();

        Assert.True(opened.Count == 0, "internals opened to another module: " + string.Join(", ", opened));
        Assert.Equal(["DocRelay.Templates.Contracts -> DocRelay.Billing.Infrastructure"], FriendsOutsideTheModule("DocRelay.Templates.Contracts",
            ["DocRelay.Templates.Infrastructure", "DocRelay.UnitTests", "DocRelay.Billing.Infrastructure"])); // the control
    }

    private static IEnumerable<string> FriendsOutsideTheModule(string assembly, IEnumerable<string> friends) => friends
        .Select(static f => f.Split(',')[0]).Where(f => !f.EndsWith("Tests", StringComparison.Ordinal) && Module(f) != Module(assembly)).Select(f => $"{assembly} -> {f}");

    private static string Module(string assembly) => string.Join('.', assembly.Split('.').Take(2));

    /// <summary>The negative controls: every way to expose a declaration is found, and an internal one is not reported.</summary>
    [Fact]
    public void An_exposed_declaration_is_reported()
    {
        Assert.Equal(["Exposed.Field", "Exposed.Method", "Exposed.Property"], ExposedDeclarations(typeof(Exposed)).Order(StringComparer.Ordinal));
        Assert.Empty(ExposedDeclarations(typeof(Hidden)));
    }

    /// <summary>Public or protected fields, properties and method results of a visible type that hand out a declaration.</summary>
    private static IEnumerable<string> ExposedDeclarations(Type type)
    {
        if (!type.IsVisible)
        {
            return [];
        }

        var fields = type.GetFields(All).Where(static f => f.FieldType == typeof(ModuleJobType) && (f.IsPublic || f.IsFamily || f.IsFamilyOrAssembly)).Select(static f => f.Name);
        var properties = type.GetProperties(All).Where(static p => p.PropertyType == typeof(ModuleJobType) && p.GetMethod is { } g && (g.IsPublic || g.IsFamily || g.IsFamilyOrAssembly))
            .Select(static p => p.Name);
        var methods = type.GetMethods(All).Where(static m => m.ReturnType == typeof(ModuleJobType) && !m.IsSpecialName && (m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly))
            .Select(static m => m.Name);
        return fields.Concat(properties).Concat(methods).Select(name => $"{type.Name}.{name}");
    }
}

/// <summary>Fixture: a declaration visible outside its assembly, three times.</summary>
public static class Exposed
{
    public static readonly ModuleJobType Field = new("fixture.exposed", JobLane.Default, ExternalOutcomePolicy.None);

    public static ModuleJobType Property => Field;

    public static ModuleJobType Method() => Field;
}

/// <summary>Fixture: the approved form.</summary>
public static class Hidden
{
    internal static readonly ModuleJobType Field = new("fixture.hidden", JobLane.Default, ExternalOutcomePolicy.None);

    internal static ModuleJobType Property => Field;
}
