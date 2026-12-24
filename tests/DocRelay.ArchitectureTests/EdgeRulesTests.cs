using System.Reflection;
using DocRelay.ArchitectureTests.ModuleRules;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;

namespace DocRelay.ArchitectureTests;

/// <summary>ARCH-C3 and ARCH-C4, and the kinds of ARCH-C6: what one member of a component names of another one (ADR-019 §2.3; matrix rows M9 to M12).</summary>
public sealed class EdgeRulesTests(ModuleCycleFixture fixture, ProductionCode production)
{
    private const string Contracts = "DocRelay.Workspaces.Contracts";
    private const string Kinds = ModuleCycleFixture.BetaContracts + ".Cases.KindsOfTypes";

    /// <summary>The real edge from Billing to Workspaces, as an entry would allow it today.</summary>
    private static readonly ModuleEdge Real = new("Billing", "Workspaces",
    [
        new($"{Contracts}.IWorkspaceAccessQuery", AllowedKind.Port), new($"{Contracts}.WorkspaceAccess", AllowedKind.Port),
        new($"{Contracts}.IWorkspaceBillingProfileQuery", AllowedKind.Port), new($"{Contracts}.WorkspaceBillingProfile", AllowedKind.Port),
        new($"{Contracts}.WorkspaceCreated", AllowedKind.Event),
    ]);

    private static ModuleEdge AlphaToBeta => ModuleCycleFixture.Entry.Edges[0];

    // ---------- M9: every form in which code names a type ----------

    [Theory]
    [InlineData("AsAParameter", "Extra", "parameter")]
    [InlineData("AsAResult", "Extra", "result")]
    [InlineData("AsALocal", "Extra", "local")]
    [InlineData("AsAField", "Extra", "field")]
    [InlineData("AsAClosureField", "Extra", "field")]
    [InlineData("AsAStateMachineField", "Extra", "field")]
    [InlineData("InACast", "Extra", "castclass")]
    [InlineData("InAnIs", "Extra", "isinst")]
    [InlineData("InATypeof", "Extra", "ldtoken")]
    [InlineData("InAnArray", "Extra", "newarr")]
    [InlineData("AsATypeArgument", "Extra", "newobj, inside a type")]
    [InlineData("InAGenericMethod", "Extra", "generic method")]
    [InlineData("AsAnAttribute", "ExtraAttribute", "attribute")]
    [InlineData("AsAnAttributeOfAParameter", "ExtraAttribute", "attribute")]
    [InlineData("AsATypeArgumentOfAnAttribute", "Extra", "attribute, inside a type")]
    [InlineData("AsABaseType", "ExtraBase", "base type")]
    [InlineData("AsAnInterface", "IExtra", "interface")]
    [InlineData("AsAConstraint", "IExtra", "constraint")]
    [InlineData("AsAConstraintOfAMethod", "IExtra", "constraint")]
    [InlineData("InACatch", "ExtraException", "catch")]
    [InlineData("AsAFunctionPointer", "Extra", "function pointer")]
    [InlineData("InACallOfAFunctionPointer", "Extra", "call of a function pointer")]
    [InlineData("InTheSignatureOfAMember", "Extra", "signature of a member")]
    [InlineData("AsTheOwnerOfAField", "ExtraStruct", "ldfld")]
    public void M9_an_unlisted_type_is_reported_in_every_form(string name, string type, string form)
    {
        var solution = fixture.With(name, "Unlisted");
        var violations = EdgeRules.Types(solution, AlphaToBeta);
        Assert.Contains(violations, v => v.EndsWith($" names {ModuleCycleFixture.BetaContracts}.Cases.Unlisted.{type} ({form}), which Alpha -> Beta does not allow", StringComparison.Ordinal));
        Assert.All(violations, v => Assert.Contains($".Cases.{name}.", v, StringComparison.Ordinal));

        var allowed = AlphaToBeta with { Types = [.. AlphaToBeta.Types, new($"{ModuleCycleFixture.BetaContracts}.Cases.Unlisted.{type}", AllowedKind.Port)] };
        Assert.Empty(EdgeRules.Types(solution, allowed));
    }

    // ---------- M10: a real edge ----------

    /// <summary>Outside a component nothing pins an edge, so the test takes the list from the code: at least the five types of today.</summary>
    [Fact]
    public void M10_a_real_edge_is_exact()
    {
        var used = production.Solution.TypesOf("Billing").SelectMany(static t => t.Mentions).Where(static m => m.Type.Assembly == Contracts).Select(static m => m.Type.FullName).ToHashSet(StringComparer.Ordinal);
        Assert.Superset(Real.Types.Select(static t => t.FullName).ToHashSet(StringComparer.Ordinal), used);
        var exact = Real with { Types = [.. used.Select(static t => new AllowedType(t, AllowedKind.Port))] };
        Assert.Empty(EdgeRules.Types(production.Solution, exact));

        var one = EdgeRules.Types(production.Solution, exact with { Types = [.. exact.Types.Where(static t => t.FullName != $"{Contracts}.WorkspaceBillingProfile")] });
        Assert.NotEmpty(one);
        Assert.All(one, static v => Assert.Matches("^DocRelay.Billing\\..* names DocRelay.Workspaces.Contracts.WorkspaceBillingProfile \\(.*\\), which Billing -> Workspaces does not allow$", v));

        Assert.Equal([$"Billing -> Workspaces allows {Contracts}.AssemblyReference, which nothing uses"],
            EdgeRules.Types(production.Solution, exact with { Types = [.. exact.Types, new($"{Contracts}.AssemblyReference", AllowedKind.Port)] }));
    }

    // ---------- M11: kinds ----------

    [Theory]
    [InlineData("Deeper", AllowedKind.Port, null)] // the surface goes over any number of steps
    [InlineData("Outside", AllowedKind.Port, "it is neither an interface nor in the public surface of an allowed one")]
    [InlineData("HasAnOpenSubtype", AllowedKind.Port, "it is not sealed")]
    [InlineData("OpenSubtype", AllowedKind.Port, "it is not sealed")]
    [InlineData("CorrectEvent", AllowedKind.Event, null)]
    [InlineData("OpenEvent", AllowedKind.Event, "it is not sealed")]
    [InlineData("EventWithoutAName", AllowedKind.Event, "it is neither a sealed record with the constants Name and SchemaVersion nor in the public surface of an allowed one")]
    [InlineData("EventWithoutAVersion", AllowedKind.Event, "it is neither a sealed record with the constants Name and SchemaVersion nor in the public surface of an allowed one")]
    [InlineData("InSurface", AllowedKind.Event, "it is neither a sealed record with the constants Name and SchemaVersion nor in the public surface of an allowed one")] // it belongs to the port, not to an event
    [InlineData("CorrectEvent", AllowedKind.Port, "it is neither an interface nor in the public surface of an allowed one")]
    [InlineData("Missing", AllowedKind.Port, "the Contracts of Beta have no such type")]
    public void M11_only_ports_events_and_their_surface_can_be_allowed(string type, AllowedKind kind, string? why)
    {
        var types = new List<AllowedType> { new($"{Kinds}.IListed", AllowedKind.Port), new($"{Kinds}.{type}", kind) };
        var violations = Shape(fixture.With("KindsOfTypes"), ModuleCycleFixture.Entry with { Edges = [AlphaToBeta with { Types = types }, ModuleCycleFixture.Entry.Edges[1]] });
        Assert.Equal(why is null ? [] : [$"registry entry {{Alpha, Beta}}: edge Alpha -> Beta allows {Kinds}.{type} as {kind}, but {why}"], violations);
    }

    [Fact]
    public void M11_the_real_edge_and_the_real_closed_hierarchy_are_accepted()
    {
        var entry = ModuleCycleFixture.Entry with
        {
            Members = ["Billing", "Workspaces", "Templates"],
            Edges = [Real, new("Billing", "Templates",
            [
                new("DocRelay.Templates.Contracts.RequirementFields.IRequirementFieldCodec", AllowedKind.Port), new("DocRelay.Templates.Contracts.RequirementFields.RequirementFieldConfig", AllowedKind.Port),
                new("DocRelay.Templates.Contracts.RequirementFields.FileFieldConfig", AllowedKind.Port),
            ])],
        };
        Assert.Empty(Shape(production.Solution, entry));
    }

    // ---------- M12: events ----------

    [Fact]
    public void M12_the_real_event_is_named_only_by_its_handler_and_its_registration() => Assert.Empty(EdgeRules.Events(production.Solution, Real));

    /// <summary>Both registrations of today name their handler, and use the constant of their event.</summary>
    [Fact]
    public void M12_both_real_registrations_are_correct()
    {
        var registrations = EdgeRules.Registrations(production.Solution.Types).Where(r => production.Solution.Catalog.Read(r.Event)!.Name is "AuditRequested" or "WorkspaceCreated").ToList();
        Assert.Equal(2, registrations.Count);
        Assert.All(registrations, r => Assert.Empty(EdgeRules.Violations(r, production.Solution.Catalog.Read(r.Event)!, [production.Solution.Catalog.Read(r.Handler)!])));
        Assert.Equal("eventName", typeof(IntegrationEventServiceCollectionExtensions).GetMethod(nameof(IntegrationEventServiceCollectionExtensions.AddIntegrationEventHandler), BindingFlags.Public | BindingFlags.Static)!
            .GetParameters()[EdgeRules.EventNameArgument].Name);
    }

    [Theory]
    [InlineData("EventInAMapper", "Mapper.Map names DocRelay.Tests.ModuleCycles.Beta.Contracts.BetaOpened (parameter), which only its handler and its registration may")]
    [InlineData("EventInAnEndpoint", "which only its handler and its registration may")]
    [InlineData("EventInAPort", "Access.Go names DocRelay.Tests.ModuleCycles.Beta.Contracts.BetaOpened (newobj), which only its handler and its registration may")]
    [InlineData("EventInALambda", "BetaOpened (isinst), which only its handler and its registration may")]
    [InlineData("EventInAField", "Other names DocRelay.Tests.ModuleCycles.Beta.Contracts.BetaOpened (field), which only its handler and its registration may")] // no instruction to attribute it to
    [InlineData("RegisteredTwice", "Alpha registers DocRelay.Tests.ModuleCycles.Beta.Contracts.BetaOpened 2 times")]
    [InlineData("HandledTwice", "Alpha has 2 handlers of DocRelay.Tests.ModuleCycles.Beta.Contracts.BetaOpened")]
    public void M12_another_use_of_the_event_is_reported(string name, string expected)
    {
        var violations = EdgeRules.Events(fixture.With(name), AlphaToBeta);
        Assert.Contains(violations, v => v.Contains(expected, StringComparison.Ordinal));
        Assert.All(violations, v => Assert.Contains($".Cases.{name}.", v, StringComparison.Ordinal));
    }

    /// <summary>With two events on one edge, the handler of the one may not name the other.</summary>
    [Theory]
    [InlineData("HandlerNamesAnotherEvent", "ClosedHandler.HandleAsync names DocRelay.Tests.ModuleCycles.Beta.Contracts.BetaOpened (newobj), which only its handler and its registration may")]
    [InlineData("TwoEventsWithTheirHandlers", null)]
    public void M12_the_handler_of_one_event_names_no_other(string name, string? expected)
    {
        var second = new[] { "BetaClosed", "ClosedBy" }.Select(static t => new AllowedType($"{ModuleCycleFixture.BetaContracts}.Cases.SecondEvent.{t}", AllowedKind.Event));
        var violations = EdgeRules.Events(fixture.With(name, "SecondEvent"), AlphaToBeta with { Types = [.. AlphaToBeta.Types, .. second] });
        if (expected is null)
        {
            Assert.Empty(violations);
        }
        else
        {
            Assert.Contains(violations, v => v.Contains(expected, StringComparison.Ordinal));
            Assert.All(violations, v => Assert.Contains($".Cases.{name}.ClosedHandler", v, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("RegistersAnotherHandler", "OtherHandler for DocRelay.Tests.ModuleCycles.Beta.Contracts.BetaOpened, which is not its handler")]
    [InlineData("RegistersAnotherName", "registers DocRelay.Tests.ModuleCycles.Beta.Contracts.BetaOpened as \"beta.closed\" instead of \"beta.opened\"")]
    [InlineData("RegistersAComputedName", "under a name that is no literal")]
    [InlineData("RegistersAChosenName", "under a name that is no literal")]
    [InlineData("NamesTheEventBesideTheRegistration", "BetaOpened (ldtoken), which only its handler and its registration may")]
    [InlineData("RegistersInItsOwnWay", null)]
    public void M12_only_a_registration_with_the_handler_and_the_literal_name_passes(string name, string? expected)
    {
        // The correct registration goes, so that the one of the case is the only one.
        var solution = fixture.Changed(static assemblies => assemblies.Single(static a => a.Name == ModuleCycleFixture.AlphaApplication).Types.RemoveAll(static t => t.Name == "AlphaRegistration"), name);
        var violations = EdgeRules.Events(solution, AlphaToBeta);
        if (expected is null)
        {
            Assert.Empty(violations);
        }
        else if (name == "RegistersAnotherHandler")
        {
            // Two reasons that belong together: a second handler exists, and it is the one that is registered.
            var registration = Assert.Single(EdgeRules.Registrations(solution.TypesOf("Alpha")));
            Assert.Contains(EdgeRules.Violations(registration, solution.Catalog.Read(registration.Event)!, [solution.Types.Single(static t => t.Name == "BetaOpenedHandler")]), v => v.Contains(expected, StringComparison.Ordinal));
            Assert.Contains(violations, static v => v.Contains("has 2 handlers", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains(expected, Assert.Single(violations), StringComparison.Ordinal);
        }
    }

    private List<string> Shape(CompiledSolution solution, ModuleCycle entry) => RegistryRules.Shape(solution, [entry], _ => production.Tests);
}
