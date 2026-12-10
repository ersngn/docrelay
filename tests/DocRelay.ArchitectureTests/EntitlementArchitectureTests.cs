using System.Reflection;
using System.Text.RegularExpressions;
using DocRelay.Api;
using DocRelay.Billing.Contracts;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Security;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// ENT-00 guardrails (docs/evidence/ENT-00.md §9: ARCH-E1..E6, T-10, T-11). ARCH-E3 has no production caller to check today;
/// it guards the gated stories, and T-10 proves its predicate on fixtures so it cannot pass vacuously.
/// </summary>
public sealed partial class EntitlementArchitectureTests
{
    private static readonly List<Assembly> Production = IlCalls.DocRelayAssemblies();

    private static readonly MethodInfo CheckAsync = typeof(IEntitlementQuery).GetMethod(nameof(IEntitlementQuery.CheckAsync))!;

    // ---------- ARCH-E1, ARCH-E2 ----------

    [Fact]
    public void ARCH_E1_billing_contracts_reference_nothing_and_hold_only_the_plain_entitlement_types()
    {
        var contracts = typeof(IEntitlementQuery).Assembly;
        Assert.Equal("DocRelay.Billing.Contracts", contracts.GetName().Name);
        Assert.DoesNotContain(contracts.GetReferencedAssemblies(), static a => a.Name!.StartsWith("DocRelay.", StringComparison.Ordinal));
        Assert.Equal(
            ["AssemblyReference", nameof(EntitlementDecision), nameof(EntitlementDimension), nameof(IEntitlementQuery)],
            contracts.GetExportedTypes().Select(static t => t.Name).Order(StringComparer.Ordinal));
        Assert.True(typeof(EntitlementDecision).IsEnum);
        Assert.True(typeof(EntitlementDimension) is { IsSealed: true, IsClass: true });
        Assert.Empty(typeof(EntitlementDimension).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.True(typeof(IEntitlementQuery).IsInterface);
    }

    [Fact]
    public void ARCH_E2_the_only_production_provider_is_the_fail_closed_default()
    {
        var implementations = Production.SelectMany(static a => a.GetTypes())
            .Where(static t => t is { IsClass: true, IsAbstract: false } && typeof(IEntitlementQuery).IsAssignableFrom(t))
            .Select(static t => $"{t.Assembly.GetName().Name}:{t.FullName}")
            .ToList();
        Assert.Equal(["DocRelay.Billing.Infrastructure:DocRelay.Billing.Infrastructure.Entitlements.NoEntitlementQuery"], implementations);
    }

    // ---------- ARCH-E3 and its fixture self-test T-10 ----------

    /// <summary>
    /// ARCH-E3: a call of <see cref="IEntitlementQuery.CheckAsync"/> is allowed only in a module Application assembly, and only
    /// if every caller chain reaching it inside that assembly starts at a command handler's <c>HandleAsync</c>. A chain from
    /// <c>ReplayAsync</c>, an authorizer, a query handler, an integration-event handler or any other entry point is a violation;
    /// a method reached only through an interface or a delegate has no resolvable caller and is itself a (rejected) entry point.
    /// </summary>
    internal static List<string> CallSiteViolations(IReadOnlyCollection<Type> types, Func<Type, bool> isModuleApplication)
    {
        var inSet = types.ToHashSet();
        var calls = types.SelectMany(static t => IlCalls.CallSites(t.Assembly).Where(c => c.OwnerType == t)).ToList();
        var callers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var ownerTypes = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var call in calls)
        {
            ownerTypes[call.Owner] = call.OwnerType;
            if (call.Callee.DeclaringType is { } declaring && inSet.Contains(declaring))
            {
                var callee = $"{declaring.FullName}.{call.Callee.Name}";
                (callers.TryGetValue(callee, out var set) ? set : callers[callee] = new(StringComparer.Ordinal)).Add(call.Owner);
            }
        }

        var violations = new List<string>();
        foreach (var site in calls.Where(static c => c.Callee == CheckAsync || c.Callee.Name == "CheckAsync" && c.Callee.DeclaringType == typeof(IEntitlementQuery))
                     .Select(static c => c.Owner).Distinct(StringComparer.Ordinal))
        {
            if (!isModuleApplication(ownerTypes[site]))
            {
                violations.Add($"{site}: not in a module Application assembly");
                continue;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>([site]);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                if (!seen.Add(current))
                {
                    continue;
                }

                if (callers.TryGetValue(current, out var up) && up.Count > 0)
                {
                    foreach (var caller in up)
                    {
                        pending.Push(caller);
                    }
                }
                else if (!IsCommandHandle(current, ownerTypes))
                {
                    violations.Add($"{site}: reached from {current}, which is not a command HandleAsync");
                }
            }
        }

        return violations;
    }

    private static bool IsCommandHandle(string owner, Dictionary<string, Type> ownerTypes)
    {
        if (!owner.EndsWith(".HandleAsync", StringComparison.Ordinal) || !ownerTypes.TryGetValue(owner, out var type))
        {
            return false;
        }

        var generic = type.GetInterfaces().Where(static i => i.IsGenericType).Select(static i => i.GetGenericTypeDefinition()).ToList();
        // A type that is also a query or event handler is ambiguous: its HandleAsync overloads share one owner name (fail closed).
        return generic.Contains(typeof(ICommandHandler<,>))
            && !generic.Contains(typeof(IQueryHandler<,>))
            && !generic.Contains(typeof(IIntegrationEventHandler<>));
    }

    private static bool IsModuleApplicationAssembly(Type type) => ModuleApplication().IsMatch(type.Assembly.GetName().Name!);

    [Fact]
    public void ARCH_E3_production_calls_of_the_port_come_only_from_command_handling_in_module_application_assemblies()
    {
        IlCalls.Unresolved.Clear();
        var violations = CallSiteViolations(Production.SelectMany(static a => a.GetTypes()).ToList(), IsModuleApplicationAssembly);
        Assert.Empty(violations);
        Assert.Empty(IlCalls.Unresolved);
    }

    [Fact]
    public void T_10_the_call_site_predicate_accepts_command_handling_and_rejects_every_other_entry_point()
    {
        var fixtures = typeof(EntitlementFixtures.DirectHandler).Assembly.GetTypes()
            .Where(static t => t.Namespace == typeof(EntitlementFixtures.DirectHandler).Namespace)
            .ToList();
        var violations = CallSiteViolations(fixtures, static t => !t.Name.StartsWith("Infrastructure", StringComparison.Ordinal));

        string Fx(string member) => $"{typeof(EntitlementFixtures.DirectHandler).Namespace}.{member}";
        var flagged = violations.Select(static v => v[..v.IndexOf(':', StringComparison.Ordinal)]).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToList();
        Assert.Equal(
            new[]
            {
                Fx("Authorizer.AuthorizeAsync"),                // an authorizer
                Fx("EventHandler.HandleAsync"),                 // an integration-event handler
                Fx("Gate.GateAsync"),                           // reached only through an interface
                Fx("InfrastructureGate.GateAsync"),             // not a module Application type
                Fx("QueryHandler.HandleAsync"),                 // a query handler
                Fx("SharedGate.GateAsync"),                     // shared by HandleAsync and ReplayAsync
            }.Order(StringComparer.Ordinal),
            flagged);
        Assert.Contains(violations, v => v.StartsWith(Fx("SharedGate.GateAsync"), StringComparison.Ordinal)
            && v.Contains("ReplayAsync", StringComparison.Ordinal));
        // Accepted, so absent: DirectHandler.HandleAsync (direct) and HelperGate.GateAsync (reached only from HandleAsync).
    }

    // ---------- ARCH-E4 / T-11: the dimension set equals the contract's gated operations ----------

    [Fact]
    public void ARCH_E4_T_11_the_dimensions_equal_the_gated_operations_of_the_api_specification_and_openapi()
    {
        var root = ProjectGraph.FindRepositoryRoot();
        var dimensions = EntitlementDimension.All.Select(static d => d.OperationName).Order(StringComparer.Ordinal).ToList();

        // The validator's rule (scripts/check_dependency_plan.py plan_gated_stories): an operation section whose errors list
        // QUOTA_EXCEEDED or PLAN_RESTRICTED.
        var spec = File.ReadAllText(Path.Combine(root, "docs", "api", "API_Specification.md"));
        var fromSpecification = SpecOperation().Matches(spec)
            .Where(static m => m.Groups[2].Value.Contains("QUOTA_EXCEEDED", StringComparison.Ordinal)
                || m.Groups[2].Value.Contains("PLAN_RESTRICTED", StringComparison.Ordinal))
            .Select(static m => m.Groups[1].Value).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(dimensions, fromSpecification);

        // The S10_37 rule over openapi.yaml: an operation whose responses list PLAN_RESTRICTED or QUOTA_EXCEEDED. The
        // operationId is the operation name in camelCase (first letter lower-cased).
        var fromOpenApi = GatedOperationIds(Path.Combine(root, "docs", "api", "openapi.yaml"));
        Assert.Equal(dimensions.Select(static d => char.ToLowerInvariant(d[0]) + d[1..]).Order(StringComparer.Ordinal), fromOpenApi);
    }

    private static List<string> GatedOperationIds(string openApi)
    {
        var result = new SortedSet<string>(StringComparer.Ordinal);
        string? operation = null;
        var inOperation = false;
        foreach (var line in File.ReadLines(openApi))
        {
            if (OpenApiPath().IsMatch(line) || OpenApiMethod().IsMatch(line))
            {
                operation = null;
                inOperation = OpenApiMethod().IsMatch(line);
            }
            else if (inOperation && OpenApiOperationId().Match(line) is { Success: true } id)
            {
                operation = id.Groups[1].Value;
            }
            else if (operation is not null && GatedCode().IsMatch(line))
            {
                result.Add(operation);
            }
            else if (line.StartsWith("components:", StringComparison.Ordinal))
            {
                break;
            }
        }

        return [.. result];
    }

    // ---------- ARCH-E5: ungated modules never reference Billing ----------

    [Theory]
    [InlineData("Identity")]
    [InlineData("Workspaces")]
    [InlineData("Contacts")]
    [InlineData("Templates")]
    public void ARCH_E5_an_ungated_module_references_no_billing_assembly(string module)
    {
        var assemblies = Production.Where(a => a.GetName().Name!.StartsWith($"DocRelay.{module}.", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(assemblies);
        foreach (var assembly in assemblies)
        {
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), static r => r.Name!.StartsWith("DocRelay.Billing.", StringComparison.Ordinal));
        }

        var root = ProjectGraph.FindRepositoryRoot();
        foreach (var project in Directory.EnumerateFiles(Path.Combine(root, "src", "Modules", module), "*.csproj", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain("DocRelay.Billing.", File.ReadAllText(project), StringComparison.Ordinal);
        }
    }

    // ---------- ARCH-E6: the probe never reaches production ----------

    [Fact]
    public void ARCH_E6_no_production_assembly_or_endpoint_module_contains_a_test_probe()
    {
        Assert.DoesNotContain(Production.SelectMany(static a => a.GetTypes()),
            static t => t.Name.Contains("Probe", StringComparison.Ordinal) || t.Name.Contains("GrantingEntitlement", StringComparison.Ordinal));
        Assert.All(ApiModuleCatalog.Endpoints, static e =>
            Assert.DoesNotContain("Tests", e.GetType().Assembly.GetName().Name!, StringComparison.Ordinal));
    }

    [GeneratedRegex(@"^DocRelay\.\w+\.Application$", RegexOptions.CultureInvariant)]
    private static partial Regex ModuleApplication();

    [GeneratedRegex(@"#### (\w+) — \w+ `[^`]+`(.*?)(?=\n#### |\n## |\z)", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex SpecOperation();

    [GeneratedRegex(@"^  (/\S*):$")]
    private static partial Regex OpenApiPath();

    [GeneratedRegex(@"^    (get|post|put|patch|delete):$")]
    private static partial Regex OpenApiMethod();

    [GeneratedRegex(@"^      operationId: (\w+)$")]
    private static partial Regex OpenApiOperationId();

    [GeneratedRegex(@"^\s+- (PLAN_RESTRICTED|QUOTA_EXCEEDED)$")]
    private static partial Regex GatedCode();
}
