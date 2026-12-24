using DocRelay.ArchitectureTests.ModuleRules;

namespace DocRelay.ArchitectureTests;

/// <summary>ARCH-C1, ARCH-C2, the shape of the registry (ARCH-C6) and ARCH-C8 (ADR-019 §2.2, §2.6; matrix rows M1 to M8, M24, M26 and M37).</summary>
public sealed class ModuleGraphTests(ModuleCycleFixture fixture, ProductionCode production)
{
    private static readonly ModuleEdges RealWithABackEdge = new(Edges("Billing Workspaces", "Workspaces Billing"), Edges("Billing Workspaces", "Workspaces Billing"), Edges("Billing Workspaces", "Workspaces Billing"), Unexplained());

    // ---------- production ----------

    /// <summary>M7: the first registration has to change this test, together with an owner-approved design.</summary>
    [Fact]
    public void The_registry_is_empty() => AssertRegistryIsEmpty(ModuleCycleRegistry.Entries);

    [Fact]
    public void M7_a_registry_with_an_entry_fails_that_test() => Assert.ThrowsAny<Xunit.Sdk.XunitException>(static () => AssertRegistryIsEmpty([ModuleCycleFixture.Entry]));

    [Fact]
    public void C1_neither_the_projects_nor_the_assemblies_form_a_cycle()
    {
        Assert.True(production.Solution.Projects.Count >= 67);
        Assert.Equal(production.Solution.Projects.Count, production.Solution.Assemblies.Count);
        Assert.Empty(ModuleGraphRules.Cycles(production.Solution));
    }

    /// <summary>
    /// ARCH-C2 to ARCH-C6 for the registry as it is. A story that registers a cycle adds its entry, and this test then holds the code to every row of
    /// it. That is a check of the structure: it does not prove the duties of Amendment A2.7.
    /// </summary>
    [Fact]
    public void C2_to_C6_the_production_code_and_the_registry_agree() =>
        AssertNone(RegistryRules.Violations(production.Solution, ModuleCycleRegistry.Entries, LockOrderSettings.Production, RegistryRules.ReadTestAssembly));

    /// <summary>The rule sees the six edges of today, so it does not pass because it sees nothing. A later story may add an edge that closes no cycle.</summary>
    [Fact]
    public void M2_the_real_graph_has_the_six_known_edges_and_no_cycle()
    {
        var edges = ModuleEdges.Of(production.Solution);
        var known = Edges("Billing Workspaces", "Contacts Audit", "Contacts Workspaces", "Templates Audit", "Templates Workspaces", "Workspaces Audit");
        Assert.Superset(known, edges.InProjects.ToHashSet());
        Assert.Superset(known, edges.InCode.ToHashSet());
        Assert.Superset(known, edges.WithTypes.ToHashSet());
        Assert.Empty(ModuleGraphRules.Violations(edges, []));
    }

    [Fact]
    public void C8_every_production_assembly_was_read_and_nothing_unknown_lies_beside_it()
    {
        var root = ProjectGraph.FindRepositoryRoot();
        AssertNone(ScanRules.Violations(production.Solution.Assemblies.Select(static a => a.Name), production.Solution.Projects.Select(static p => p.Name), Beside(), TestProjects(root)));
    }

    // ---------- M1, M2: cycles ----------

    [Fact]
    public void M1_a_cycle_of_projects_or_assemblies_is_named()
    {
        Assert.Equal(["project cycle: A, B"], ModuleGraphRules.Cycles("project", [new("A", "B"), new("B", "A"), new("C", "A")]));
        Assert.Equal(["assembly cycle: A, B, C"], ModuleGraphRules.Cycles("assembly", [new("A", "B"), new("B", "C"), new("C", "A"), new("C", "D")]));
        Assert.Equal(["project cycle: A"], ModuleGraphRules.Cycles("project", [new("A", "A")]));
        Assert.Empty(ModuleGraphRules.Cycles("project", [new("A", "B"), new("B", "C"), new("A", "C")]));

        // The same through a whole solution.
        ProjectInfo Project(string name, string reference) => new(name, [reference], [], [], []);
        Assert.Equal(["project cycle: DocRelay.Audit.Application, DocRelay.Audit.Domain"],
            ModuleGraphRules.Cycles(new CompiledSolution([], [Project("DocRelay.Audit.Application", "DocRelay.Audit.Domain"), Project("DocRelay.Audit.Domain", "DocRelay.Audit.Application")], PlatformTypes.OfTestHost())));
        var (first, second) = (new AssemblyModel { Name = "DocRelay.First" }, new AssemblyModel { Name = "DocRelay.Second" });
        first.References.Add(second.Name);
        second.References.Add(first.Name);
        Assert.Equal(["assembly cycle: DocRelay.First, DocRelay.Second"], ModuleGraphRules.Cycles(new CompiledSolution([first, second], [], PlatformTypes.OfTestHost())));
    }

    [Fact]
    public void M2_an_edge_back_from_workspaces_is_reported_with_its_members_and_edges() =>
        Assert.Equal(["module cycle {Billing, Workspaces} is not registered: Billing -> Workspaces, Workspaces -> Billing"], ModuleGraphRules.Violations(RealWithABackEdge, []));

    // ---------- M3, M4: exact entries ----------

    [Fact]
    public void M3_only_the_exact_entry_passes()
    {
        var exact = Entry("Billing Workspaces", "Workspaces Billing");
        Assert.Empty(ModuleGraphRules.Violations(RealWithABackEdge, [exact]));

        Assert.Equal(2, ModuleGraphRules.Violations(RealWithABackEdge, [exact with { Members = ["Billing", "Workspaces", "Audit"] }]).Count); // one member more: the cycle is not registered, the entry has none
        Assert.Equal(["registry entry {Billing, Workspaces}: the code has no such cycle"], ModuleGraphRules.Violations(Real("Billing Workspaces"), [exact]));
        Assert.Equal(["module cycle {Billing, Workspaces} is registered more than once"], ModuleGraphRules.Violations(RealWithABackEdge, [exact, exact]));
    }

    [Fact]
    public void M3_an_entry_with_one_member_fewer_fails()
    {
        var three = Real("A B", "B C", "C A");
        Assert.Empty(ModuleGraphRules.Violations(three, [Entry("A B", "B C", "C A")]));
        Assert.Equal(["module cycle {A, B, C} is not registered: A -> B, B -> C, C -> A", "registry entry {A, B}: the code has no such cycle"], ModuleGraphRules.Violations(three, [Entry("A B", "B A")]));
    }

    [Fact]
    public void M3_two_cycles_joined_by_a_one_way_edge_stay_two()
    {
        var joined = Real("A B", "B A", "B C", "C D", "D C");
        Assert.Empty(ModuleGraphRules.Violations(joined, [Entry("A B", "B A"), Entry("C D", "D C")]));
        Assert.Equal(3, ModuleGraphRules.Violations(joined, [Entry("A B", "B A", "B C", "C D", "D C")]).Count); // one entry for both
    }

    [Fact]
    public void M4_an_edge_that_the_code_does_not_have_or_that_is_not_listed_is_named()
    {
        var three = Real("A B", "B C", "C A");
        Assert.Equal(["registry entry {A, B, C}: edge B -> A is registered, but the code has none"], ModuleGraphRules.Violations(three, [Entry("A B", "B C", "C A", "B A")]));
        Assert.Equal(["registry entry {A, B, C}: edge A -> C is not registered"], ModuleGraphRules.Violations(Real("A B", "B C", "C A", "A C"), [Entry("A B", "B C", "C A")]));
    }

    // ---------- M5, M6: project files and compiled code agree ----------

    [Fact]
    public void The_correct_component_passes_every_rule_with_its_exact_entry() =>
        AssertNone(RegistryRules.Violations(fixture.With(), [ModuleCycleFixture.Entry], ModuleCycleFixture.Settings(), RegistryRules.ReadTestAssembly));

    [Fact]
    public void The_correct_component_fails_without_an_entry() =>
        Assert.Equal(["module cycle {Alpha, Beta} is not registered: Alpha -> Beta, Beta -> Alpha"], RegistryRules.Violations(fixture.With(), [], ModuleCycleFixture.Settings(), RegistryRules.ReadTestAssembly));

    [Fact]
    public void M5_an_edge_in_the_project_files_only_is_reported()
    {
        var solution = fixture.Changed(static assemblies =>
        {
            var beta = assemblies.Single(static a => a.Name == ModuleCycleFixture.BetaApplication);
            beta.References.Remove(ModuleCycleFixture.AlphaContracts);
            beta.Types.RemoveAll(static t => t.Name == "PeekHandler" || t.DeclaringType?.Name == "PeekHandler");
        });
        Assert.Equal(["registry entry {Alpha, Beta}: edge Beta -> Alpha stands only in the project files"], ModuleGraphRules.Violations(ModuleEdges.Of(solution), [ModuleCycleFixture.Entry]));
    }

    [Fact]
    public void M5_an_edge_in_the_compiled_code_only_is_reported()
    {
        var correct = fixture.With();
        var projects = correct.Projects.Select(static p => p.Name == ModuleCycleFixture.BetaApplication ? p with { ProjectReferences = [.. p.ProjectReferences.Where(static r => r != ModuleCycleFixture.AlphaContracts)] } : p).ToList();
        Assert.Equal(
            [
                "registry entry {Alpha, Beta}: edge Beta -> Alpha stands only in the compiled code",
                $"registry entry {{Alpha, Beta}}: no project reference explains {ModuleCycleFixture.BetaApplication} -> {ModuleCycleFixture.AlphaContracts}",
            ],
            ModuleGraphRules.Violations(ModuleEdges.Of(new CompiledSolution(correct.Assemblies, projects, PlatformTypes.OfTestHost(), ModuleCycleFixture.Classify)), [ModuleCycleFixture.Entry]));
    }

    /// <summary>A constant or <c>nameof</c> leaves no type in the compiled code, even if the reference stays.</summary>
    [Fact]
    public void M5_an_edge_that_names_no_type_is_reported()
    {
        var solution = fixture.Changed(static assemblies =>
            assemblies.Single(static a => a.Name == ModuleCycleFixture.BetaApplication).Types.RemoveAll(static t => t.Name == "PeekHandler" || t.DeclaringType?.Name == "PeekHandler"));
        Assert.Equal(["registry entry {Alpha, Beta}: edge Beta -> Alpha names no type"], ModuleGraphRules.Violations(ModuleEdges.Of(solution), [ModuleCycleFixture.Entry]));
    }

    /// <summary>
    /// M6: Billing.Infrastructure reaches the Contracts of Workspaces only through Billing.Application. That is a path, so an edge inside a component
    /// may have it.
    /// </summary>
    [Fact]
    public void M6_a_reference_over_another_project_counts()
    {
        var infrastructure = production.Solution.Projects.Single(static p => p.Name == "DocRelay.Billing.Infrastructure");
        Assert.DoesNotContain("DocRelay.Workspaces.Contracts", infrastructure.ProjectReferences);
        Assert.Contains("DocRelay.Workspaces.Contracts", production.Solution.Assemblies.Single(static a => a.Name == "DocRelay.Billing.Infrastructure").References);

        var real = ModuleEdges.Of(production.Solution);
        Assert.Empty(real.Unexplained);
        var back = new Edge("Workspaces", "Billing");
        var edges = real with { InProjects = real.InProjects.Append(back).ToHashSet(), InCode = real.InCode.Append(back).ToHashSet(), WithTypes = real.WithTypes.Append(back).ToHashSet() };
        Assert.Empty(ModuleGraphRules.Violations(edges, [Entry("Billing Workspaces", "Workspaces Billing")]));
    }

    // ---------- M8: DependencyRules ----------

    [Fact]
    public void M8_find_violations_reports_a_cycle_and_accepts_a_registered_one()
    {
        ProjectInfo Project(string name, params string[] references) => new(name, references, [], [], []);
        ProjectInfo[] projects =
        [
            Project("DocRelay.Collections.Application", "DocRelay.Billing.Contracts"), Project("DocRelay.Billing.Application", "DocRelay.Collections.Contracts"),
            Project("DocRelay.Collections.Contracts"), Project("DocRelay.Billing.Contracts"),
        ];
        Assert.StartsWith("Module dependency cycle: ", Assert.Single(DependencyRules.FindViolations(projects)), StringComparison.Ordinal);
        Assert.Single(DependencyRules.FindViolations(projects, []));
        Assert.Single(DependencyRules.FindViolations(projects, [Entry("Collections Workspaces", "Workspaces Collections")])); // another cycle
        Assert.Empty(DependencyRules.FindViolations(projects, [Entry("Billing Collections", "Collections Billing")]));
    }

    // ---------- M24: the shape of an entry ----------

    [Fact]
    public void M24_an_incomplete_entry_is_refused()
    {
        var entry = ModuleCycleFixture.Entry;
        Assert.Empty(Shape(entry));

        AssertRefused("needs two or more different members", entry with { Members = ["Alpha"] });
        AssertRefused("needs two or more different members", entry with { Members = ["Alpha", "Beta", "Beta"] });
        AssertRefused("Gamma is no module", entry with { Members = ["Alpha", "Beta", "Gamma"] });
        Assert.Contains("Alpha is a member of more than one registry entry", Shape(entry, entry));

        const string approval = "needs the approving design under docs/, its commit, the date and the owner's approval";
        AssertRefused(approval, entry with { Approval = entry.Approval with { Design = "somewhere" } });
        AssertRefused(approval, entry with { Approval = entry.Approval with { Commit = "main" } });
        AssertRefused(approval, entry with { Approval = entry.Approval with { Date = default } });
        AssertRefused(approval, entry with { Approval = entry.Approval with { OwnerApproval = " " } });

        AssertRefused("needs a lock order", entry with { LockOrder = [] });
        AssertRefused("needs a lock order", entry with { LockOrder = ["one"] });
        AssertRefused("needs a lock order", entry with { LockOrder = ["one", "one"] });
        AssertRefused("names no interleaving test", entry with { InterleavingTests = [] });

        AssertRefused("edge Alpha -> Gamma does not connect two members", entry with { Edges = [.. entry.Edges, new("Alpha", "Gamma", entry.Edges[0].Types)] });
        AssertRefused("edge Alpha -> Beta or one of its types stands there twice", entry with { Edges = [.. entry.Edges, entry.Edges[0]] });
        AssertRefused("edge Alpha -> Beta or one of its types stands there twice", entry with { Edges = [entry.Edges[0] with { Types = [.. entry.Edges[0].Types, entry.Edges[0].Types[0]] }, entry.Edges[1]] });
        AssertRefused("edge Beta -> Alpha allows no type", entry with { Edges = [entry.Edges[0], entry.Edges[1] with { Types = [] }] });
        AssertRefused("the Contracts of Beta have no such type", entry with { Edges = [entry.Edges[0] with { Types = [.. entry.Edges[0].Types, new($"{ModuleCycleFixture.BetaContracts}.Unknown", AllowedKind.Port)] }, entry.Edges[1]] });
    }

    [Fact]
    public void M24_methods_carry_their_signature_and_exceptions_a_reason()
    {
        var entry = ModuleCycleFixture.Entry;
        var (command, job) = (entry.Methods.CommandHandlers[0], entry.Methods.JobExceptions[0]);
        AssertRefused("Handler.HandleAsync is written without its signature", With([command with { Method = "Handler.HandleAsync" }], [], []));
        AssertRefused("IGuard.Recheck is written without its signature", With([command with { Rechecks = ["IGuard.Recheck"] }], [], []));
        AssertRefused("Writer.GuardAsync(System.Int32) is written without its signature", With([], [new("Writer.GuardAsync(System.Int32)", [ModuleCycleFixture.Recheck])], []));
        AssertRefused("a method without a name is written without its signature", With([], [], [job with { PortMember = "" }]));
        AssertRefused("is listed more than once", With([command, command], [], []));
        AssertRefused("is listed more than once", With([], [], [job, job]));
        AssertRefused("has no reason", With([], [], [job with { Reason = "" }]));

        ModuleCycle With(CommandHandlerRow[] commands, OwnRecheckRow[] own, JobExceptionRow[] jobs) => entry with { Methods = new(commands, own, jobs) };
    }

    /// <summary>
    /// M25: an approval on the closed list is exact as well. With the row that uses it, the whole check passes for a cycle with a re-check of that kind.
    /// </summary>
    [Fact]
    public void M25_an_approval_of_a_re_check_that_no_entry_uses_is_reported()
    {
        var solution = fixture.With("TwoHandlers");
        var handlers = solution.Types.Where(static t => ModuleCycleFixture.CaseOf(t) is not null).SelectMany(static t => t.Methods).Where(static m => m.Name == "HandleAsync").Select(static m => m.Key).ToList();
        var (accept, reserve) = (handlers.Single(static k => k.Contains("AcceptHandler", StringComparison.Ordinal)), handlers.Single(static k => k.Contains("ReserveHandler", StringComparison.Ordinal)));
        var (entry, methods) = (ModuleCycleFixture.Entry, ModuleCycleFixture.Entry.Methods);
        var exact = entry with
        {
            Edges = [entry.Edges[0] with { Types = [.. entry.Edges[0].Types, new($"{ModuleCycleFixture.BetaContracts}.IInvitation", AllowedKind.Port)] }, entry.Edges[1]],
            Methods = methods with { CommandHandlers = [.. methods.CommandHandlers, new(accept, [ModuleCycleFixture.LockInvitation]), new(reserve, [ModuleCycleFixture.Recheck])] },
        };
        AssertNone(RegistryRules.Violations(solution, [exact], ModuleCycleFixture.Settings(accept), RegistryRules.ReadTestAssembly));
        Assert.Equal([$"{ModuleCycleFixture.LockInvitation} is approved for {reserve}, but no registry entry lists the two together"],
            RegistryRules.Violations(solution, [exact], ModuleCycleFixture.Settings(accept, reserve), RegistryRules.ReadTestAssembly));
    }

    // ---------- M26: interleaving tests ----------

    [Fact]
    public void M26_an_interleaving_test_has_to_exist_in_the_running_configuration()
    {
        const string here = "DocRelay.ArchitectureTests";
        var entry = ModuleCycleFixture.Entry;
        Assert.Empty(Shape(entry with { InterleavingTests = [new(here, $"{here}.ModuleGraphTests.The_registry_is_empty"), new(here, $"{here}.PortRulesTests.M13_a_foreign_implementation_or_subtype_is_reported")] })); // a fact and a theory
        AssertRefused($"{here}.ModuleGraphTests.AssertNone is no test", entry with { InterleavingTests = [new(here, $"{here}.ModuleGraphTests.AssertNone")] });
        AssertRefused($"{here} has no {here}.ModuleGraphTests.Missing", entry with { InterleavingTests = [new(here, $"{here}.ModuleGraphTests.Missing")] });
        AssertRefused("the test project DocRelay.MissingTests is not built in this configuration", entry with { InterleavingTests = [new("DocRelay.MissingTests", $"{here}.ModuleGraphTests.The_registry_is_empty")] });
    }

    // ---------- M37: completeness ----------

    [Fact]
    public void M37_an_assembly_that_is_missing_or_unknown_is_reported()
    {
        Assert.Empty(ScanRules.Violations(["A", "B"], ["A", "B"], ["A", "B", "Tests"], ["Tests"]));
        Assert.Equal(["B was not read"], ScanRules.Violations(["A"], ["A", "B"], ["A", "B"], []));
        Assert.Equal(["C.dll belongs to no project"], ScanRules.Violations(["A"], ["A"], ["A", "C"], ["Tests"]));
        Assert.Equal(["C was read, but is no project under src"], ScanRules.Violations(["A", "C"], ["A"], ["A"], []));

        // A production DLL that is gone stops the reading itself.
        Assert.Throws<FileNotFoundException>(static () => AssemblyReader.Read(Path.Combine(AppContext.BaseDirectory, "DocRelay.Missing.dll")));
    }

    // ---------- the fixtures ----------

    /// <summary>No fixture is left without a test: every case stands in a test of this project by its name.</summary>
    [Fact]
    public void Every_case_of_the_fixtures_is_used()
    {
        var sources = string.Concat(Directory.EnumerateFiles(Path.Combine(ProjectGraph.FindRepositoryRoot(), "tests", "DocRelay.ArchitectureTests"), "*Tests.cs").Select(File.ReadAllText));
        Assert.True(fixture.Cases.Count > 200, $"{fixture.Cases.Count} cases");
        Assert.Equal([], fixture.Cases.Where(c => !sources.Contains($"\"{c}\"", StringComparison.Ordinal)));
    }

    // ---------- helpers ----------

    private static void AssertRegistryIsEmpty(IReadOnlyList<ModuleCycle> entries) => Assert.Empty(entries);

    private static void AssertNone(IReadOnlyList<string> violations) => Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));

    private List<string> Shape(params ModuleCycle[] entries) => RegistryRules.Shape(fixture.With(), entries, p => p == production.Tests.Name ? production.Tests : RegistryRules.ReadTestAssembly(p));

    private void AssertRefused(string expected, ModuleCycle entry) => Assert.Contains(Shape(entry), v => v.Contains(expected, StringComparison.Ordinal));

    private static HashSet<Edge> Edges(params string[] edges) => [.. edges.Select(static e => new Edge(e.Split(' ')[0], e.Split(' ')[1]))];

    private static ILookup<Edge, string> Unexplained() => Array.Empty<string>().ToLookup(static _ => default(Edge));

    private static ModuleEdges Real(params string[] edges) => new(Edges(edges), Edges(edges), Edges(edges), Unexplained());

    /// <summary>An entry with these edges and all their modules. Only the graph rules look at it.</summary>
    private static ModuleCycle Entry(params string[] edges) => ModuleCycleFixture.Entry with
    {
        Members = [.. Edges(edges).SelectMany(static e => new[] { e.Source, e.Target }).Distinct().Order(StringComparer.Ordinal)],
        Edges = [.. Edges(edges).Select(static e => new ModuleEdge(e.Source, e.Target, []))],
    };

    private static IEnumerable<string> Beside() => Directory.EnumerateFiles(AppContext.BaseDirectory, "DocRelay.*.dll").Select(static f => Path.GetFileNameWithoutExtension(f)!);

    private static IEnumerable<string> TestProjects(string root) => Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.csproj", SearchOption.AllDirectories).Select(static f => Path.GetFileNameWithoutExtension(f)!);
}
