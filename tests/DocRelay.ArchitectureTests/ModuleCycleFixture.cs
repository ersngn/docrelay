using DocRelay.ArchitectureTests.ModuleRules;

[assembly: AssemblyFixture(typeof(DocRelay.ArchitectureTests.ModuleCycleFixture))]

namespace DocRelay.ArchitectureTests;

/// <summary>
/// The made-up modules Alpha and Beta (design §4.8). They use each other's Contracts, so they form a real compiled module cycle, for which
/// <see cref="Entry"/> is the exact registry entry. A case is one namespace under <c>Cases</c>. A rule runs on the correct part plus one case and has
/// to name that case and nothing else, so no case can answer for another one.
/// </summary>
public sealed class ModuleCycleFixture
{
    public const string AlphaApplication = Prefix + "Alpha.Application";
    public const string AlphaContracts = Prefix + "Alpha.Contracts";
    public const string BetaApplication = Prefix + "Beta.Application";
    public const string BetaContracts = Prefix + "Beta.Contracts";
    public const string Recheck = BetaContracts + ".IMembership.RecheckAsync(System.Threading.CancellationToken):System.Threading.Tasks.Task`1<System.Boolean>";
    public const string RecheckNow = BetaContracts + ".IMembership.RecheckNowAsync(System.Threading.CancellationToken):System.Threading.Tasks.ValueTask`1<System.Boolean>";
    public const string LockInvitation = BetaContracts + ".IInvitation.LockAsync(System.Threading.CancellationToken):System.Threading.Tasks.Task`1<System.Boolean>";
    public const string ReleaseByKey = BetaContracts + ".IQuota.ReleaseAsync(System.String,System.Threading.CancellationToken):System.Threading.Tasks.Task";

    private const string Prefix = "DocRelay.Tests.ModuleCycles.";
    private const string Result = "System.Threading.Tasks.Task`1<DocRelay.BuildingBlocks.Application.Results.Result`1<System.Boolean>>";

    private readonly List<AssemblyModel> _buildingBlocks = [.. new[] { DependencyRules.BuildingBlocksApplication, DependencyRules.BuildingBlocksInfrastructure }.Select(ReadBeside)];
    private readonly List<AssemblyModel> _assemblies = ReadCopy();
    private readonly PlatformTypes _platform = PlatformTypes.OfTestHost();
    private readonly List<ProjectInfo> _projects = [.. Projects.Select(static p => ProjectGraph.Load(Path.Combine(ProjectGraph.FindRepositoryRoot(), "tests", p, p + ".csproj")))];

    /// <summary>The exact entry of the correct part.</summary>
    internal static ModuleCycle Entry { get; } = new()
    {
        Members = ["Alpha", "Beta"],
        Edges =
        [
            new("Alpha", "Beta", [Port("IQuota"), Port("QuotaState"), Port("QuotaLevel"), Port("QuotaRule"), Port("QuotaRule+Limit"), Port("IMembership"), new($"{BetaContracts}.BetaOpened", AllowedKind.Event)]),
            new("Beta", "Alpha", [new($"{AlphaContracts}.IAlphaAccess", AllowedKind.Port), new($"{AlphaContracts}.AlphaState", AllowedKind.Port)]),
        ],
        Approval = new("docs/evidence/MADE-UP.md", "0123abc", new DateOnly(2026, 12, 24), "made up for the fixtures"),
        LockOrder = ["Beta membership", "Beta quota"],
        InterleavingTests = [new("DocRelay.ArchitectureTests", "DocRelay.ArchitectureTests.ModuleGraphTests.The_registry_is_empty")],
        Methods = new(
            [
                new($"{AlphaApplication}.ReserveHandler.HandleAsync({AlphaApplication}.Reserve,System.Threading.CancellationToken):{Result}", [Recheck]),
                new($"{AlphaApplication}.ReserveHandler.ReplayAsync({AlphaApplication}.Reserve,DocRelay.BuildingBlocks.Application.Idempotency.IdempotencyReceipt,System.Threading.CancellationToken):{Result}", [Recheck]),
            ],
            [],
            [new($"{AlphaApplication}.ReleaseJob.ApplyAsync(DocRelay.BuildingBlocks.Infrastructure.Messaging.JobRow,System.Threading.CancellationToken):{Result}", ReleaseByKey, "it gives back what a finished run holds")]),
    };

    /// <summary>What the lock-order check knows about the made-up modules. The invitation is approved for no method, unless a test says so.</summary>
    internal static LockOrderSettings Settings(params string[] mayLockTheInvitation) =>
        LockOrderSettings.Production with { Rechecks = [new(Recheck), new(RecheckNow), new(LockInvitation, mayLockTheInvitation)] };

    /// <summary>The four fixture projects.</summary>
    public static IReadOnlyList<string> Projects { get; } = [AlphaApplication, AlphaContracts, BetaApplication, BetaContracts];

    /// <summary>Every case in the fixture assemblies.</summary>
    internal IReadOnlyList<string> Cases => [.. _assemblies.SelectMany(static a => a.Types).Select(CaseOf).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>The correct part with the named cases.</summary>
    internal CompiledSolution With(params string[] cases) => Compose(_assemblies, cases);

    /// <summary>The same from a copy of the fixtures and of SharedKernel that the test may change first.</summary>
    internal CompiledSolution Changed(Action<IReadOnlyList<AssemblyModel>> change, params string[] cases)
    {
        var copy = ReadCopy();
        change(copy);
        return Compose(copy, cases);
    }

    internal static ProjectClassification Classify(string name) =>
        name.StartsWith(Prefix, StringComparison.Ordinal) && name[Prefix.Length..].Split('.') is [var module, var layer] ? new(ProjectKind.Module, module, Enum.Parse<Layer>(layer)) : DependencyRules.Classify(name);

    /// <summary>The case that a type belongs to; null for the correct part.</summary>
    internal static string? CaseOf(TypeModel type) => type.FullName.Split(".Cases.") is [_, var rest] ? rest.Split('.')[0] : null;

    private static AllowedType Port(string name) => new($"{BetaContracts}.{name}", AllowedKind.Port);

    private static AssemblyModel ReadBeside(string name) => AssemblyReader.Read(Path.Combine(AppContext.BaseDirectory, name + ".dll"));

    private static List<AssemblyModel> ReadCopy() =>
    [
        ReadBeside(DependencyRules.SharedKernel),
        .. Projects.Select(static p => RegistryRules.ReadTestAssembly(p) ?? throw new InvalidOperationException($"{p} is not built in this configuration")),
    ];

    private CompiledSolution Compose(IEnumerable<AssemblyModel> assemblies, string[] cases)
    {
        var chosen = assemblies.Select(a => Projects.Contains(a.Name) ? a.With(a.Types.Where(t => CaseOf(t) is not { } name || cases.Contains(name))) : a).ToList();
        var unknown = cases.Except(chosen.SelectMany(static a => a.Types).Select(CaseOf)).ToList();
        Assert.True(unknown.Count == 0, $"no such case: {string.Join(", ", unknown)}");
        return new CompiledSolution([.. _buildingBlocks, .. chosen], _projects, _platform, Classify);
    }
}
