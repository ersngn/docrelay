using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using DocRelay.ArchitectureTests.ModuleRules;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// The reader behind the rules (ADR-019 §3, design §4.2; matrix rows M39 to M41): it fails closed, tells equally named types apart, and depends on no
/// order.
/// </summary>
public sealed class AssemblyReaderTests(ModuleCycleFixture fixture, ProductionCode production)
{
    private const string Handler = ModuleCycleFixture.BetaApplication + ".Quota";
    private const string Method = "ReserveAsync";

    // ---------- M39: what cannot be read is an error that names the place ----------

    [Fact]
    public void M39_the_untouched_fixture_can_be_read() => Assert.Contains(AssemblyReader.Read(Image()).Types, static t => t.FullName == Handler);

    [Theory]
    [InlineData(0x0A00FFFFu, "token 0A00FFFF does not exist")] // a member reference beyond the table
    [InlineData(0x0600FFFFu, "token 0600FFFF does not exist")] // a method beyond the table
    [InlineData(0x20000001u, "")] // an assembly is no operand
    public void M39_a_token_that_does_not_exist_is_an_error(uint token, string expected) => AssertUnreadable(PatchBody(static (body, code) => code + 1, BitConverter.GetBytes(token)), expected);

    [Fact]
    public void M39_an_unknown_opcode_is_an_error() => AssertUnreadable(PatchBody(static (body, code) => code, [0x24]), "unknown opcode 24");

    [Fact]
    public void M39_a_signature_that_ends_too_early_is_an_error()
    {
        var image = Image().ToArray();
        using var pe = new PEReader(ImmutableArray.Create(image));
        var metadata = pe.GetMetadataReader();
        var signature = metadata.MethodDefinitions.Select(metadata.GetMethodDefinition).Single(m => metadata.GetString(m.Name) == Method && metadata.GetString(metadata.GetTypeDefinition(m.GetDeclaringType()).Name) == "Quota").Signature;
        image[pe.PEHeaders.MetadataStartOffset + metadata.GetHeapMetadataOffset(HeapIndex.Blob) + metadata.GetHeapOffset(signature)] = 1; // the length of the blob
        AssertUnreadable([.. image], "");
    }

    [Fact]
    public void M39_a_framework_type_that_cannot_be_found_is_an_error()
    {
        var platform = PlatformTypes.OfTestHost();
        Assert.Equal(TypeKind.Delegate, platform.Find(new TypeId("System.Runtime", "System.Action")).Kind); // over a type forward
        Assert.Contains("System.NoSuchType", Assert.Throws<UnreadableCodeException>(() => platform.Find(new TypeId("System.Runtime", "System.NoSuchType"))).Message, StringComparison.Ordinal);
        Assert.Contains("NoSuchAssembly", Assert.Throws<UnreadableCodeException>(() => platform.Find(new TypeId("NoSuchAssembly", "System.Action"))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void M39_a_reference_into_an_assembly_that_was_not_read_is_an_error()
    {
        var correct = fixture.With();
        var error = Assert.Throws<UnreadableCodeException>(() => new TypeCatalog([.. correct.Assemblies.Where(static a => a.Name != ModuleCycleFixture.BetaContracts)], PlatformTypes.OfTestHost()));
        Assert.Contains(ModuleCycleFixture.BetaContracts, error.Message, StringComparison.Ordinal);
    }

    // ---------- M40: identity by assembly and name ----------

    /// <summary>The compiler writes the same type into several assemblies of a module. With names alone one of them would answer for the other.</summary>
    [Fact]
    public void M40_two_types_with_the_same_name_stay_two()
    {
        var solution = fixture.With();
        var closure = PortRules.Closure(solution, solution.Types.Single(static t => t.Name == "AlphaAccess"));
        Assert.Equal([ModuleCycleFixture.AlphaApplication, ModuleCycleFixture.AlphaContracts], closure.Where(static t => t.Name == "<>z__ReadOnlyArray`1").Select(static t => t.Assembly.Name).Order(StringComparer.Ordinal));
    }

    // ---------- M41: no dependence on order or on other tests ----------

    [Fact]
    public async Task M41_shuffled_models_in_parallel_give_the_same_results()
    {
        var expected = Everything(production.Solution);
        var runs = await Task.WhenAll(
            Task.Run(static () => Everything(Shuffled(1)), TestContext.Current.CancellationToken),
            Task.Run(static () => Everything(Shuffled(2)), TestContext.Current.CancellationToken),
            Task.Run(static () => IlCalls.DocRelayAssemblies().Sum(static a => IlCalls.CallSites(a).Count()).ToString(System.Globalization.CultureInfo.InvariantCulture), TestContext.Current.CancellationToken)); // ARCH-E3's reader beside it
        Assert.Equal(expected, runs[0]);
        Assert.Equal(expected, runs[1]);
    }

    private static CompiledSolution Shuffled(int seed)
    {
        var random = new Random(seed);
        var read = CompiledSolution.ReadProduction();
        var assemblies = read.Assemblies.ToArray();
        random.Shuffle(assemblies);
        foreach (var assembly in assemblies)
        {
            Shuffle(assembly.Types);
            assembly.Types.ForEach(t => Shuffle(t.Methods));
        }

        var projects = read.Projects.ToArray();
        random.Shuffle(projects);
        return new CompiledSolution(assemblies, projects, PlatformTypes.OfTestHost());

        void Shuffle<T>(List<T> items) => random.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(items));
    }

    /// <summary>The results of every rule on the production code, with controls that report something, as one text.</summary>
    private static string Everything(CompiledSolution solution)
    {
        var ports = new LockOrderScope([.. solution.TypesOf("Templates")], [], solution.ModuleOf, (_, member) => member.Owner == "DocRelay.Workspaces.Contracts.IWorkspaceAccessQuery");
        var writes = new LockOrderScope([.. solution.TypesOf("Workspaces")], [], solution.ModuleOf, static (_, member) => member.Owner.EndsWith("Store", StringComparison.Ordinal));
        return string.Join(Environment.NewLine, new IEnumerable<string>[]
        {
            ModuleGraphRules.Cycles(solution),
            ModuleGraphRules.Violations(ModuleEdges.Of(solution), [ModuleCycleFixture.Entry]),
            EdgeRules.Types(solution, new ModuleEdge("Billing", "Workspaces", [])),
            EdgeRules.Events(solution, new ModuleEdge("Billing", "Workspaces", [new("DocRelay.Workspaces.Contracts.WorkspaceCreated", AllowedKind.Event)])),
            PortRules.Violations(solution).Order(StringComparer.Ordinal),
            PortRules.Implementations(solution).OrderBy(static i => i.FullName, StringComparer.Ordinal).Select(i => $"{i}: {string.Join(", ", PortRules.Closure(solution, i).Select(static t => $"{t.Assembly.Name}|{t}").Order(StringComparer.Ordinal))}"),
            ContractsRules.Violations(solution),
            LockOrder.Check(solution.Catalog, ports, LockOrderRows.None, LockOrderSettings.Production).Violations,
            LockOrder.Check(solution.Catalog, writes, LockOrderRows.None, LockOrderSettings.Production).Violations,
        }.SelectMany(static r => r));
    }

    // ---------- helpers ----------

    private static ImmutableArray<byte> Image() => [.. File.ReadAllBytes(Path.Combine(ProjectGraph.FindRepositoryRoot(), "tests", ModuleCycleFixture.BetaApplication, "bin", RegistryRules.Configuration, "net10.0", ModuleCycleFixture.BetaApplication + ".dll"))];

    /// <summary>Overwrites bytes of one method body: at the first instruction with a member token, or just behind its opcode.</summary>
    private static ImmutableArray<byte> PatchBody(Func<byte[], int, int> place, byte[] patch)
    {
        var image = Image().ToArray();
        using var pe = new PEReader(ImmutableArray.Create(image));
        var metadata = pe.GetMetadataReader();
        var method = metadata.MethodDefinitions.Select(metadata.GetMethodDefinition).Single(m => metadata.GetString(m.Name) == Method && metadata.GetString(metadata.GetTypeDefinition(m.GetDeclaringType()).Name) == "Quota");
        var section = pe.PEHeaders.SectionHeaders[pe.PEHeaders.GetContainingSectionIndex(method.RelativeVirtualAddress)];
        var body = pe.GetMethodBody(method.RelativeVirtualAddress);
        var header = body.Size - body.GetILBytes()!.Length < 12 ? 1 : 12; // tiny or fat; this method has no protected regions
        var start = method.RelativeVirtualAddress - section.VirtualAddress + section.PointerToRawData + header;
        var model = AssemblyReader.Read(Image()).Types.Single(static t => t.FullName == Handler).Methods.Single(static m => m.Name == Method);
        var code = start + model.Body.First(static i => i.Member is not null).Offset;
        patch.CopyTo(image, place(image, code));
        return [.. image];
    }

    private static void AssertUnreadable(ImmutableArray<byte> image, string expected)
    {
        var error = Assert.Throws<UnreadableCodeException>(() => AssemblyReader.Read(image));
        Assert.Contains($"{Handler}.{Method}", error.Message, StringComparison.Ordinal);
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }
}
