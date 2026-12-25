using DocRelay.ArchitectureTests.ModuleRules;

[assembly: AssemblyFixture(typeof(DocRelay.ArchitectureTests.ProductionCode))]

namespace DocRelay.ArchitectureTests;

/// <summary>The compiled production code, read once for all tests. Nobody changes it: a test that needs another model reads its own copy.</summary>
public sealed class ProductionCode
{
    private readonly Lazy<AssemblyModel> _tests = new(static () => AssemblyReader.Read(typeof(ProductionCode).Assembly.Location));
    private readonly Lazy<CompiledSolution> _withTests;

    public ProductionCode() => _withTests = new(() => new CompiledSolution([.. Solution.Assemblies, _tests.Value], Solution.Projects, PlatformTypes.OfTestHost()));

    internal CompiledSolution Solution { get; } = CompiledSolution.ReadProduction();

    /// <summary>The assembly of these tests, for the fixtures that stand in it.</summary>
    internal AssemblyModel Tests => _tests.Value;

    internal CompiledSolution SolutionWithTests => _withTests.Value;
}
