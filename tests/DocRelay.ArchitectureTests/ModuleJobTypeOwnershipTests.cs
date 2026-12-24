using System.Reflection;
using DocRelay.ArchitectureTests.ModuleRules;
using DocRelay.BuildingBlocks.Application.Jobs;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// ADR-019 Amendment A1 (N01 design Appendix A.2, matrix T35): a module schedules only its own jobs. A declaration
/// (<see cref="ModuleJobType"/>) is never visible outside its module, and no other DocRelay assembly uses the type that holds it.
/// ADR019-T01 took this check over (ARCH-C9). The fixtures below and the cases in <c>JobTypes.cs</c> are the negative controls.
/// </summary>
public sealed class ModuleJobTypeOwnershipTests(ModuleCycleFixture fixture, ProductionCode production)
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

    /// <summary>Every declaration there is, and who names it: its own module only. A new one is added here by its story.</summary>
    [Fact]
    public void Each_declaration_is_used_by_its_own_module_only()
    {
        var assemblies = IlCalls.DocRelayAssemblies().Where(static a => !Infrastructure.Contains(a.GetName().Name)).ToList();
        var declarations = assemblies.SelectMany(static a => a.GetTypes()).SelectMany(static t => t.GetFields(All)).Where(static f => f.FieldType == typeof(ModuleJobType) && f.IsStatic)
            .ToDictionary(static f => f, static f => ((ModuleJobType)f.GetValue(null)!).Name);
        Assert.Equal(["automation.expire_notification", "automation.send_invitation"], declarations.Values.Order(StringComparer.Ordinal));

        var users = assemblies.SelectMany(static a => a.GetTypes())
            .SelectMany(static t => t.GetMethods(All).Cast<MethodBase>().Concat(t.GetConstructors(All)).SelectMany(IlCalls.Operands).OfType<FieldInfo>().Select(f => (Field: f, User: t.Assembly.GetName().Name!)))
            .Where(u => declarations.ContainsKey(u.Field)).ToList();
        Assert.NotEmpty(users);
        Assert.All(users, static u => Assert.Equal(Module(u.Field.DeclaringType!.Assembly.GetName().Name!), Module(u.User)));
    }

    /// <summary>
    /// Every place in a module that makes a job type is the initializer of a pinned declaration (ADR019-T01, matrix row M38). A job type that a method makes would escape the other tests, which look for static fields.
    /// </summary>
    [Fact]
    public void Every_place_that_makes_a_job_type_is_a_pinned_declaration() =>
        Assert.Equal(["DocRelay.Automation.Application.Invitations.NotificationJobs.ExpireNotification", "DocRelay.Automation.Application.Invitations.NotificationJobs.SendInvitation"], MakersOfJobTypes(production.Solution));

    [Theory]
    [InlineData("JobTypeMadeInAMethod", "Jobs+<GoAsync>d__0.MoveNext()")]
    [InlineData("JobTypeHandedOut", "Jobs.get_Release()")]
    [InlineData("JobTypeOfAnotherModule", "Jobs.Expire")]
    public void Another_place_that_makes_a_job_type_is_found(string name, string place) =>
        Assert.Equal([$"{ModuleCycleFixture.AlphaApplication}.AlphaJobs.Release", $"{ModuleCycleFixture.AlphaApplication}.Cases.{name}.{place}"], MakersOfJobTypes(fixture.With(name)));

    /// <summary>
    /// The same comparison as in <see cref="Each_declaration_is_used_by_its_own_module_only"/>, on the compiled model, so that it can have a faulty case (M38):
    /// a method of Beta that names the declaration of Alpha.
    /// </summary>
    [Fact]
    public void A_declaration_that_another_module_uses_is_found()
    {
        Assert.Empty(UsersInAnotherModule(production.Solution));
        Assert.Empty(UsersInAnotherModule(fixture.With("JobTypeUsed")));

        var changed = fixture.Changed(static assemblies =>
        {
            var use = assemblies.SelectMany(static a => a.Types).Single(static t => ModuleCycleFixture.CaseOf(t) == "JobTypeUsed").Methods.SelectMany(static m => m.Body).Single(static i => i.Name == "ldsfld");
            assemblies.Single(static a => a.Name == ModuleCycleFixture.BetaApplication).Types.Single(static t => t.Name == "Quota").Methods.Single(static m => m.Name == "ReserveAsync").Body.Add(use);
        }, "JobTypeUsed");
        Assert.Equal([$"{ModuleCycleFixture.BetaApplication}.Quota.ReserveAsync names {ModuleCycleFixture.AlphaApplication}.AlphaJobs.Release"], UsersInAnotherModule(changed));
    }

    private static List<string> UsersInAnotherModule(CompiledSolution solution) =>
    [
        .. from method in solution.Types.SelectMany(static t => t.Methods)
           from field in method.Body.Select(static i => i.Member).OfType<MemberUse>().Where(static m => m.Signature is null)
           where solution.Catalog.Read(field.DeclaringType.Id) is { } holder && solution.ModuleOf(holder) != solution.ModuleOf(method.Type)
               && holder.Fields.Any(f => f.Name == field.Name && f.Type.Id == TypeId.Of(typeof(ModuleJobType)))
           select $"{method} names {field.Key}",
    ];

    /// <summary>The static field that a class initializer fills, or the method if it is anything else.</summary>
    private static List<string> MakersOfJobTypes(CompiledSolution solution) =>
    [
        .. (from method in solution.Types.Where(t => solution.ModuleOf(t) is not null).SelectMany(static t => t.Methods)
            from index in Enumerable.Range(0, method.Body.Count)
            where method.Body[index] is { Name: "newobj", Member: { } made } && made.DeclaringType.Id == TypeId.Of(typeof(ModuleJobType))
            select method.Name == ".cctor" && method.Body[index + 1] is { Name: "stsfld", Member: { } field } ? $"{field.Owner}.{field.Name}" : $"{method}()").Order(StringComparer.Ordinal),
    ];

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

    /// <summary>The negative controls: a declaration handed out directly, inside another type (list, delegate) or through an out
    /// parameter is found, and an internal one is not reported.</summary>
    [Fact]
    public void An_exposed_declaration_is_reported()
    {
        Assert.Equal(["Exposed.Factory", "Exposed.Field", "Exposed.Many", "Exposed.Method", "Exposed.Property", "Exposed.TryGet"],
            ExposedDeclarations(typeof(Exposed)).Order(StringComparer.Ordinal));
        Assert.Empty(ExposedDeclarations(typeof(Hidden)));
    }

    /// <summary>Public or protected fields, properties, method results and out or ref parameters of a visible type that hand out a
    /// declaration, also as a type argument or array element.</summary>
    private static IEnumerable<string> ExposedDeclarations(Type type)
    {
        if (!type.IsVisible)
        {
            return [];
        }

        var fields = type.GetFields(All).Where(static f => Carries(f.FieldType) && (f.IsPublic || f.IsFamily || f.IsFamilyOrAssembly)).Select(static f => f.Name);
        var properties = type.GetProperties(All).Where(static p => Carries(p.PropertyType) && p.GetMethod is { } g && Accessible(g)).Select(static p => p.Name);
        var methods = type.GetMethods(All).Where(static m => !m.IsSpecialName && Accessible(m)
            && (Carries(m.ReturnType) || m.GetParameters().Any(static p => p.ParameterType.IsByRef && Carries(p.ParameterType)))).Select(static m => m.Name);
        return fields.Concat(properties).Concat(methods).Select(name => $"{type.Name}.{name}");
    }

    private static bool Accessible(MethodBase method) => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly;

    private static bool Carries(Type type) => type == typeof(ModuleJobType)
        || (type.HasElementType && Carries(type.GetElementType()!)) || type.GetGenericArguments().Any(Carries);
}

/// <summary>Fixture: a declaration visible outside its assembly in every form the test knows.</summary>
public static class Exposed
{
    public static readonly ModuleJobType Field = new("fixture.exposed", JobLane.Default, ExternalOutcomePolicy.None);

    public static ModuleJobType Property => Field;

    public static IReadOnlyList<ModuleJobType> Many => [Field];

    public static ModuleJobType Method() => Field;

    public static Func<ModuleJobType> Factory() => Method;

    public static bool TryGet(out ModuleJobType type)
    {
        type = Field;
        return true;
    }
}

/// <summary>Fixture: the approved form.</summary>
public static class Hidden
{
    internal static readonly ModuleJobType Field = new("fixture.hidden", JobLane.Default, ExternalOutcomePolicy.None);

    internal static ModuleJobType Property => Field;
}
