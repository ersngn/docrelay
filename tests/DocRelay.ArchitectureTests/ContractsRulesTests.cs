using DocRelay.ArchitectureTests.ModuleRules;

namespace DocRelay.ArchitectureTests;

/// <summary>ARCH-C7: what a Contracts assembly may hold (ADR-019 §2.4, Amendment A2.3; matrix rows M35 and M36).</summary>
public sealed class ContractsRulesTests(ModuleCycleFixture fixture, ProductionCode production)
{
    [Fact]
    public void C7_the_contracts_of_every_module_obey_the_contracts_rule()
    {
        Assert.Equal(DependencyRules.Modules.Count, production.Solution.Assemblies.Count(a => production.Solution.IsContracts(a.Name)));
        AssertNone(ContractsRules.Violations(production.Solution));
    }

    [Theory]
    [InlineData("StaticFieldThatChanges", "static field Count of System.Int32 (1)")]
    [InlineData("StaticFieldWithAList", "static field Items of System.Collections.Generic.List`1<System.Int32> (1)")]
    [InlineData("StaticPropertyWithASetter", "static property Count of System.Int32 (1)")]
    [InlineData("StaticListOfAnotherType", "static property Items of System.Collections.Generic.IReadOnlyList`1<System.Uri> (1)")]
    [InlineData("StaticMethod", "static method Go (1)")]
    [InlineData("LambdaCache", "static field <>9__")]
    [InlineData("DelegateProperty", "result System.Action of get_Work is or contains a delegate (2)")]
    [InlineData("DelegateParameter", "of RunAsync is or contains a delegate (2)")]
    [InlineData("AnyDelegateParameter", "parameter System.Delegate of RunAsync is or contains a delegate (2)")]
    [InlineData("PredicateParameter", "of RunAsync is or contains a delegate (2)")]
    [InlineData("ComparisonParameter", "of RunAsync is or contains a delegate (2)")]
    [InlineData("EventHandlerParameter", "parameter System.EventHandler of RunAsync is or contains a delegate (2)")]
    [InlineData("DelegateInAnArray", "parameter System.Collections.Immutable.ImmutableArray`1<System.Func`1<System.Threading.Tasks.Task>> of RunAsync is or contains a delegate (2)")]
    [InlineData("DelegateInAPlainArray", "parameter System.Func`1<System.Threading.Tasks.Task>[] of RunAsync is or contains a delegate (2)")]
    [InlineData("DelegateInAResult", "of FindAsync is or contains a delegate (2)")]
    [InlineData("Event", "declares an event (2)")]
    [InlineData("ObjectParameter", "parameter System.Object of RunAsync is or contains object (2)")]
    [InlineData("DynamicParameter", "parameter System.Object of RunAsync is or contains object (2)")]
    [InlineData("ObjectProperty", "result System.Object of get_Value is or contains object (2)")]
    [InlineData("InterfaceMethodWithABody", "interface method Go has a body (3)")]
    [InlineData("StaticVirtualMethodWithABody", "interface method Go has a body (3)")]
    [InlineData("ExtensionMethod", "static method Twice (1)")]
    [InlineData("EnumerableParameter", "parameter System.Collections.Generic.IEnumerable`1<System.Int32> of RunAsync is or contains an interface (4)")]
    [InlineData("ReadOnlyListParameter", "of RunAsync is or contains an interface (4)")]
    [InlineData("OwnInterfaceParameter", "of RunAsync is or contains an interface (4)")]
    [InlineData("InterfaceInAResult", "of ListAsync is or contains an interface (4)")] // the form of IActivityQuery before OD-1
    [InlineData("InterfaceAsAResult", "result System.Collections.Generic.IReadOnlyList`1<System.Int32> of List is or contains an interface (4)")]
    [InlineData("InterfaceProperty", "of get_Items is or contains an interface (4)")]
    [InlineData("OpenClass", "can be derived from outside (5)")]
    [InlineData("OpenRecord", "can be derived from outside (5)")]
    [InlineData("OpenSubtype", "can be derived from outside (5)")]
    [InlineData("GenericMethod", "method RunAsync has a type parameter, which can stand for a delegate or an interface (2, 4)")]
    [InlineData("GenericType", "Bad`1: has a type parameter, which can stand for a delegate or an interface (2, 4)")]
    [InlineData("InheritsAnInterface", "inherits from System.IAsyncDisposable, whose members no check sees as members of a port")]
    public void M35_a_prohibited_form_is_reported(string name, string expected)
    {
        var violations = ContractsRules.Violations(fixture.With(name));
        Assert.Contains(violations, v => v.Contains(expected, StringComparison.Ordinal));
        Assert.All(violations, v => Assert.Contains($".Cases.{name}.", v, StringComparison.Ordinal));
    }

    [Fact]
    public void M35_everything_that_the_rule_allows_passes() => AssertNone(ContractsRules.Violations(fixture.With("EverythingThatIsAllowed")));

    // ---------- M36: facts of a whole assembly, made in the model ----------

    [Theory]
    [InlineData("DocRelay.Tests.ModuleCycles.Beta.Application", false)]
    [InlineData("DocRelay.UnitTests", false)]
    [InlineData("DocRelay.Tests.ModuleCycles.Alpha.Application, PublicKey=00", true)]
    [InlineData("DocRelay.Api", true)]
    public void M36_a_friend_outside_the_module_is_reported(string friend, bool foreign)
    {
        var violations = ContractsRules.Violations(fixture.Changed(assemblies => Beta(assemblies).Friends.Add(friend)));
        Assert.Equal(foreign ? [$"{ModuleCycleFixture.BetaContracts}: opens its internals to {friend.Split(',')[0]} (6)"] : [], violations);
    }

    [Fact]
    public void M36_a_member_of_the_module_type_is_reported() =>
        Assert.Equal([$"{ModuleCycleFixture.BetaContracts}: <Module> declares a member (1)"], ContractsRules.Violations(fixture.Changed(static assemblies => Beta(assemblies).GlobalMembers = 1)));

    /// <summary>The reader sees such a member: the Application fixture has a module initializer.</summary>
    [Fact]
    public void M36_the_reader_sees_a_member_of_the_module_type()
    {
        Assert.Equal(1, fixture.With().Assemblies.Single(static a => a.Name == ModuleCycleFixture.AlphaApplication).GlobalMembers);
        Assert.Equal(0, fixture.With().Assemblies.Single(static a => a.Name == ModuleCycleFixture.BetaContracts).GlobalMembers);
    }

    /// <summary>
    /// The correct part has a real one of the compiler (the list of <c>AlphaKind.All</c>), which passes. A type with such a name and another shape
    /// does not.
    /// </summary>
    [Theory]
    [InlineData(true, true, false, null, true)] // the shape of the compiler
    [InlineData(false, true, false, null, false)] // no mark of the compiler
    [InlineData(true, false, false, null, false)] // not sealed
    [InlineData(true, true, true, null, false)] // public
    [InlineData(true, true, false, "System.Action", false)] // a static delegate
    [InlineData(true, true, false, "System.IDisposable", false)] // a static interface
    public void M36_an_imitated_compiler_type_is_reported(bool marked, bool isSealed, bool isPublic, string? holds, bool passes)
    {
        Assert.Contains(fixture.With().Types, static t => t.Name == "<>z__ReadOnlyArray`1" && t.Assembly.Name == ModuleCycleFixture.AlphaContracts);
        var violations = ContractsRules.Violations(fixture.Changed(assemblies =>
        {
            var flags = (isSealed ? System.Reflection.TypeAttributes.Sealed : 0) | (isPublic ? System.Reflection.TypeAttributes.Public : 0);
            var imitated = new TypeModel { Assembly = Beta(assemblies), FullName = "<>z__ReadOnlyArray`1", Name = "<>z__ReadOnlyArray`1", Flags = flags };
            if (marked)
            {
                imitated.Attributes.Add("System.Runtime.CompilerServices.CompilerGeneratedAttribute");
            }

            if (holds is not null)
            {
                imitated.Fields.Add(new FieldModel("Held", TypeUse.Definition(new TypeId("System.Runtime", holds)), System.Reflection.FieldAttributes.Static, null, [], []));
            }

            Beta(assemblies).Types.Add(imitated);
        }));

        Assert.Equal(passes ? [] : ["<>z__ReadOnlyArray`1: has the name of a compiler type, but another shape (7)"], violations);
    }

    private static AssemblyModel Beta(IEnumerable<AssemblyModel> assemblies) => assemblies.Single(static a => a.Name == ModuleCycleFixture.BetaContracts);

    private static void AssertNone(IReadOnlyList<string> violations) => Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
}
