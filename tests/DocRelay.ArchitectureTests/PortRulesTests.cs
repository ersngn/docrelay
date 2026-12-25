using DocRelay.ArchitectureTests.ModuleRules;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// ARCH-C5: who implements a port, and what the closure of an implementation names (ADR-019 §2.5, Amendments A1 and A2.2; matrix rows M13 to M23).
/// </summary>
public sealed class PortRulesTests(ModuleCycleFixture fixture, ProductionCode production)
{
    private static readonly string[] Component = ["Alpha", "Beta"];

    /// <summary>
    /// The list of ADR-019 §2.5.3 with Amendment A1, and the six types that were never put on it (design T2). The allow-list replaces it; this table
    /// only makes sure that none of them ever gets there.
    /// </summary>
    private static readonly string[] Dispatching =
    [
        "IDispatcher", "Dispatcher", "IPipelineBehavior`2", "RequestHandlerDelegate`1", "ICommandHandler`2", "IQueryHandler`2", "IIdempotentHandler`2", "IRequestAuthorizer`1", "IRequestValidator`1", "IOutbox",
        "IIntegrationEventHandler`1", "IntegrationEventRegistry", "ConsumerRegistration", "IJobTypeHandler", "CompleteJobHandler", "StartJobHandler", "FinalizeDeadJobHandler", "OutboxPublishJob", "EventDeliveryJob",
        "JobOrchestrator", "IModule", "IEndpointModule", "IMembershipLookupCoalescer", "MembershipLookupCoalescer", "IAdmissionGateObserver", "IExternalJobHandler", "IDatabaseJobHandler", "IJobExecutor", "IJobLaneGate",
        "PrepareExternalStepHandler", "JobLaneRunner", "JobTypeRegistry", "ModuleJobServiceCollectionExtensions",
        "IConsumerEffectVerifier", "ConsumerCatchUp", "ScheduleCatchUpHandler", "VerifyCatchUpHandler", "ConsumerCatchUpServiceCollectionExtensions", "Outbox",
    ];

    // ---------- production ----------

    [Fact]
    public void C5_the_production_code_obeys_the_port_rules() => AssertNone(PortRules.Violations(production.Solution));

    /// <summary>M22: every implementation is checked, and its closure is the real one: the pinned types are in it.</summary>
    [Fact]
    public void M22_the_closure_of_each_real_implementation_holds_what_it_uses()
    {
        var pinned = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["ActivityQuery"] = ["AuditDbContext", "ActivityRow", "AuditEventRow"],
            ["InvitationNotifications"] = ["InvitationPayloadProtector", "NotificationQueueStore", "AutomationDbContext", "NotificationJobs", "InvitationRules"],
            ["UnavailableInvitationNotifications"] = ["InvitationQueueResult"],
            ["SubscriptionEntitlementQuery"] = ["BillingDbContext", "EntitlementDimension"],
            ["UsageReservations"] = ["BillingDbContext", "UsageReservationRequest"],
            ["RequirementFieldCodec"] = ["RequirementFieldConfig"],
            ["WorkspaceAccessQuery"] = ["WorkspaceControlDbContext", "WorkspaceAccess", "IMembershipDirectory"],
            ["WorkspaceBillingProfileQuery"] = ["WorkspacesDbContext", "WorkspaceBillingProfile"],
            ["WorkspaceMembershipGuard"] = ["WorkspacesDbContext", "MembershipGuardResult"],
        };
        var implementations = PortRules.Implementations(production.Solution).ToList();
        Assert.Superset(pinned.Keys.ToHashSet(StringComparer.Ordinal), implementations.Select(static i => i.Name).ToHashSet(StringComparer.Ordinal)); // a new one is checked without a change here
        Assert.All(implementations.Where(i => pinned.ContainsKey(i.Name)), i => Assert.Superset(pinned[i.Name].ToHashSet(StringComparer.Ordinal), PortRules.Closure(production.Solution, i).Select(static t => t.Name).ToHashSet(StringComparer.Ordinal)));
    }

    /// <summary>M22, rule (1): Billing and Workspaces would also pass as members of one component.</summary>
    [Fact]
    public void M22_billing_and_workspaces_would_pass_inside_a_component() => AssertNone(PortRules.Violations(production.Solution, ["Billing", "Workspaces"]));

    [Fact]
    public void M23_no_context_of_a_module_overrides_a_save()
    {
        Assert.True(production.Solution.Types.Count(t => production.Solution.ModuleOf(t) is not null && production.Solution.Catalog.Derives(t, TypeId.Of(typeof(ModuleDbContext)))) >= 13);
        AssertNone(PortRules.SaveOverrides(production.Solution));
    }

    // ---------- M13: owner-only implementation ----------

    [Theory]
    [InlineData("ImplementsAPortOfBeta", "Foreign implements or derives from DocRelay.Tests.ModuleCycles.Beta.Contracts.IInvitation, which only Beta may")]
    [InlineData("ImplementsAPortOfBetaInABase", "Foreign implements or derives from DocRelay.Tests.ModuleCycles.Beta.Contracts.IInvitation, which only Beta may")]
    [InlineData("DerivesFromATypeOfBeta", "Foreign implements or derives from DocRelay.Tests.ModuleCycles.Beta.Contracts.Cases.DerivesFromATypeOfBeta.Open, which only Beta may")]
    public void M13_a_foreign_implementation_or_subtype_is_reported(string name, string expected) => AssertReported(name, PortRules.ForeignImplementations(fixture.With(name)), expected);

    [Theory]
    [InlineData("DocRelay.Api")]
    [InlineData("DocRelay.BuildingBlocks.Endpoints")]
    public void M13_an_implementation_in_a_host_or_in_building_blocks_is_reported(string assembly)
    {
        var correct = fixture.With();
        var outside = new AssemblyModel { Name = assembly };
        var foreign = new TypeModel { Assembly = outside, FullName = $"{assembly}.Foreign", Name = "Foreign", Flags = System.Reflection.TypeAttributes.Sealed };
        foreign.Interfaces.Add(TypeUse.Definition(new TypeId(ModuleCycleFixture.BetaContracts, $"{ModuleCycleFixture.BetaContracts}.IInvitation")));
        outside.Types.Add(foreign);

        Assert.Equal([$"{assembly}.Foreign implements or derives from {ModuleCycleFixture.BetaContracts}.IInvitation, which only Beta may"],
            PortRules.ForeignImplementations(new CompiledSolution([.. correct.Assemblies, outside], correct.Projects, PlatformTypes.OfTestHost(), ModuleCycleFixture.Classify)));
    }

    // ---------- M14: rule (1) ----------

    [Theory]
    [InlineData("NamesBetasPort", "Access")]
    [InlineData("NamesBetasPortInAStaticHelper", "Helper")]
    [InlineData("NamesBetasPortBehindAnOwnInterface", "QuotaStep")]
    [InlineData("NamesBetasPortInASubtype", "QuotaStep")]
    [InlineData("NamesBetasPortInAnExecutorsWork", "Access+")]
    public void M14_an_interface_of_another_member_is_reported_inside_a_component_only(string name, string type)
    {
        AssertReported(name, PortRules.Violations(fixture.With(name), Component), $".Cases.{name}.{type}", $"references {ModuleCycleFixture.BetaContracts}.IQuota");
        AssertNone(PortRules.Violations(fixture.With(name)));
    }

    // ---------- M15: rule (2) ----------

    [Fact]
    public void M15_no_dispatching_type_is_on_the_allow_list()
    {
        var buildingBlocks = production.Solution.Types.Where(static t => t.Assembly.Name.StartsWith("DocRelay.BuildingBlocks.", StringComparison.Ordinal)).ToList();
        Assert.Equal(39, Dispatching.Length);
        Assert.All(Dispatching, name => Assert.Contains(buildingBlocks, t => t.Name == name)); // the table is not out of date
        Assert.DoesNotContain(buildingBlocks, static t => Dispatching.Contains(t.Name) && PortLimits.AllowList.Contains(t.Id));
        Assert.Equal(31, PortLimits.AllowList.Count);
        Assert.All(PortLimits.AllowList, id => Assert.NotNull(production.Solution.Catalog.Read(id)));
    }

    [Theory]
    [InlineData("UsesTheDispatcherInAPort", "references DocRelay.BuildingBlocks.Application.Cqrs.IDispatcher")]
    [InlineData("PublishesInAPort", "references DocRelay.BuildingBlocks.Application.Messaging.IOutbox")]
    [InlineData("UsesATypeOnNoList", "references DocRelay.BuildingBlocks.Application.Idempotency.IdempotencyOptions")]
    public void M15_a_type_that_is_not_on_the_allow_list_is_reported(string name, string expected) => AssertReported(name, PortRules.Violations(fixture.With(name)), expected);

    [Fact]
    public void M15_a_new_shared_kernel_type_is_reported()
    {
        var solution = fixture.Changed(static assemblies =>
        {
            var kernel = assemblies.Single(static a => a.Name == DependencyRules.SharedKernel);
            kernel.Types.Add(new TypeModel { Assembly = kernel, FullName = "DocRelay.SharedKernel.Bus", Name = "Bus", Flags = System.Reflection.TypeAttributes.Sealed });
            assemblies.SelectMany(static a => a.Types).Single(static t => t.Name == "AlphaStore").OwnMentions.Add(new Mention(new TypeId(kernel.Name, "DocRelay.SharedKernel.Bus"), "field"));
        });

        Assert.Equal([$"{ModuleCycleFixture.AlphaApplication}.AlphaStore references DocRelay.SharedKernel.Bus"], PortRules.Violations(solution));
    }

    // ---------- M16: rule (3) ----------

    [Theory]
    [InlineData("LocatesInAProvider", "IServiceProvider")]
    [InlineData("LocatesInAScopeFactory", "IServiceScopeFactory")]
    [InlineData("LocatesInAScope", "IServiceScope")]
    [InlineData("LocatesWithActivatorUtilities", "ActivatorUtilities")]
    [InlineData("LocatesWithAnExtension", "ServiceProviderServiceExtensions")]
    [InlineData("LocatesInAKeyedProvider", "IKeyedServiceProvider")]
    [InlineData("LocatesInTheRequest", "IServiceProvider")]
    [InlineData("TakesTheProviderOfTheRequest", "IServiceProvider")] // only the signature of HttpContext.RequestServices shows it
    public void M16_service_location_is_reported(string name, string locator) => AssertReported(name, PortRules.Violations(fixture.With(name)), $"Access locates services ({locator})");

    [Fact]
    public void M16_the_same_class_without_that_call_passes() => AssertNone(PortRules.Violations(fixture.With("HoldsTheRequest")));

    // ---------- M17: rule (4) ----------

    [Theory]
    [InlineData("RunsMethodBase", "invokes through MethodBase.Invoke")]
    [InlineData("RunsAConstructor", "invokes through ConstructorInfo.Invoke")]
    [InlineData("RunsAMemberByName", "invokes through Type.InvokeMember")]
    [InlineData("FindsATypeByName", "invokes through Type.GetType")]
    [InlineData("ActivatesByName", "invokes through Activator.CreateInstance")]
    [InlineData("CompilesALambda", "invokes through LambdaExpression.Compile")]
    [InlineData("CompilesATypedLambda", "invokes through Expression`1.Compile")]
    [InlineData("InvokesDynamically", "invokes through Delegate.DynamicInvoke")]
    [InlineData("CreatesADelegate", "invokes through Delegate.CreateDelegate")]
    [InlineData("CreatesADelegateFromAMethod", "invokes through MethodInfo.CreateDelegate")]
    [InlineData("FindsATypeInAnAssembly", "invokes through Assembly.GetType")]
    [InlineData("LoadsAnAssembly", "invokes through Assembly.Load")]
    [InlineData("WrapsAFunctionPointer", "invokes through Marshal.GetDelegateForFunctionPointer")]
    [InlineData("TakesAFunctionPointer", "invokes through RuntimeMethodHandle.GetFunctionPointer")]
    [InlineData("MakesAProxy", "invokes through DispatchProxy.Create")]
    [InlineData("EmitsCode", "binds or builds code at run time (DynamicMethod)")]
    [InlineData("BindsAtRunTime", "binds or builds code at run time (Binder)")]
    [InlineData("ReadsAppContextData", "invokes through AppContext.GetData")]
    [InlineData("RunsAMethodInvoker", "binds or builds code at run time (MethodInvoker)")]
    [InlineData("RunsAConstructorInvoker", "binds or builds code at run time (ConstructorInvoker)")]
    [InlineData("ReadsAPropertyByReflection", "invokes through PropertyInfo.GetValue")]
    [InlineData("WritesAPropertyByReflection", "invokes through PropertyInfo.SetValue")]
    [InlineData("AccessesPrivateCode", "binds or builds code at run time (UnsafeAccessorAttribute)")]
    public void M17_an_invoking_member_is_reported(string name, string expected) => AssertReported(name, PortRules.Violations(fixture.With(name)), expected);

    /// <summary>
    /// The correct part: an EF Core query, <c>object.GetType</c>, a set of strings and an override of <c>OnConfiguring</c> stand in this closure.
    /// </summary>
    [Fact]
    public void M17_a_query_and_get_type_pass()
    {
        var solution = fixture.With();
        var closure = PortRules.Closure(solution, solution.Types.Single(static t => t.Name == "AlphaAccess"));
        Assert.Superset(new HashSet<string>(StringComparer.Ordinal) { "AlphaAccess", "AccessBase", "AlphaStore", "AlphaDbContext", "AlphaRow", "AlphaState", "AlphaKind" }, closure.Select(static t => t.Name).ToHashSet(StringComparer.Ordinal));
        Assert.Contains(closure.SelectMany(static t => t.Mentions), static m => m is { Type.FullName: "System.Object", Member: "GetType" });
        AssertNone(PortRules.Violations(solution, Component));
    }

    // ---------- M18: rule (5) ----------

    [Theory]
    [InlineData("HoldsAnyDelegate", "Delegate")]
    [InlineData("HoldsAMulticastDelegate", "MulticastDelegate")]
    [InlineData("HoldsATimerCallback", "TimerCallback")]
    [InlineData("HoldsAnEventHandler", "EventHandler`1")]
    [InlineData("HoldsAConverter", "Converter`2")]
    [InlineData("HoldsAnAction", "Action")]
    [InlineData("HoldsAnOwnDelegate", "Own")]
    [InlineData("HoldsAnInterface", "IDisposable")]
    [InlineData("HoldsASetOfObjects", "IReadOnlyList`1")]
    [InlineData("HoldsAnObject", "Object")]
    [InlineData("HoldsAVolatileAction", "Action")]
    public void M18_a_static_field_that_can_hold_foreign_code_is_reported(string name, string type) => AssertReported(name, PortRules.Violations(fixture.With(name)), $"Access.Held is a static holder of {type}");

    [Fact]
    public void M18_immutable_sets_generated_logging_and_compiler_caches_pass()
    {
        var solution = fixture.With("HoldsOnlyWhatIsAllowed");
        var fields = solution.Types.Where(static t => ModuleCycleFixture.CaseOf(t) is not null).SelectMany(static t => t.Fields).Where(static f => f.IsStatic).ToList();
        Assert.Contains(fields, static f => f.GeneratedBy.Contains("Microsoft.Extensions.Logging.Generators"));
        Assert.Contains(fields, static f => f.Name.StartsWith("<>9__", StringComparison.Ordinal));
        Assert.Contains(fields, static f => f.Name.StartsWith("<0>__", StringComparison.Ordinal));
        AssertNone(PortRules.Violations(solution));
    }

    // ---------- M19: code that runs around the data access ----------

    [Theory]
    [InlineData("InterceptorLocates", "Interceptor")]
    [InlineData("DerivedInterceptorLocates", "Interceptor")]
    [InlineData("ValidatorLocates", "Validator")]
    [InlineData("DerivedValidatorLocates", "Validator")]
    public void M19_an_interceptor_or_validator_belongs_to_the_closure(string name, string type) => AssertReported(name, PortRules.Violations(fixture.With(name)), $"{type} locates services (IServiceProvider)");

    [Fact]
    public void M19_a_design_time_factory_stays_outside() => AssertNone(PortRules.Violations(fixture.With("DesignTimeFactoryLocates")));

    // ---------- M20: every step of the closure ----------

    [Theory]
    [InlineData("LocatesInAStaticHelper", "Helper locates services")]
    [InlineData("LocatesBehindAnOwnInterface", "Step locates services")]
    [InlineData("LocatesInASubtype", "ProviderStep locates services")]
    [InlineData("LocatesInALambda", "Access+<>c locates services")]
    [InlineData("LocatesInAnIterator", "Access+<Go>d__0 locates services")]
    [InlineData("LocatesInALocalFunction", "Access locates services")]
    [InlineData("LocatesAfterAnAwait", "Access+<GoAsync>d__0 locates services")]
    [InlineData("HoldsAroundANestedType", "Outer.Held is a static holder of Action")]
    [InlineData("HoldsInAGeneratedTypeThatNothingNames", "Access+Cache.Held is a static holder of Action")]
    public void M20_a_forbidden_use_behind_one_step_is_reported(string name, string expected) => AssertReported(name, PortRules.Violations(fixture.With(name)), expected);

    // ---------- M21: factories and registration ----------

    [Theory]
    [InlineData("MadeByAFactoryLambda")]
    [InlineData("MadeByAFactoryMethod")]
    [InlineData("MadeByActivatorUtilities")]
    [InlineData("MadeWithAKeyedProvider")]
    [InlineData("MadeWithTheProviderClass")]
    public void M21_a_factory_is_reported(string name) => AssertReported(name, PortRules.Violations(fixture.With(name)), $"is a factory: it takes a service provider and names {ModuleCycleFixture.AlphaApplication}.Cases.{name}.Access");

    [Fact]
    public void M21_a_registration_by_type_passes() => AssertNone(PortRules.Violations(fixture.With("RegisteredByType")));

    /// <summary>
    /// The registration class of a port names none of the five types through which N01's check recognises service location, as a parameter or
    /// otherwise.
    /// </summary>
    [Theory]
    [InlineData("RegistersLikeAutomation", false)]
    [InlineData("RegistersWithAFactoryLambda", true)]
    [InlineData("RegistersWithAFactoryMethod", true)]
    [InlineData("RegistersWithABuiltProvider", true)]
    [InlineData("RegistersWithAScopeFactory", true)]
    public void M21_a_registration_class_that_locates_a_service_is_found(string name, bool locates)
    {
        var solution = fixture.With(name);
        var registration = solution.Types.Single(static t => ModuleCycleFixture.CaseOf(t) is not null && t.Name == "Registration");
        Assert.Equal(locates, PortRules.Closure(solution, registration).SelectMany(static t => t.Mentions).Any(static m => PortRules.IsN01Locator(m.Type)));
    }

    [Fact]
    public void M21_the_five_locating_types_are_those_of_N01()
    {
        Type[] five = [typeof(IServiceProvider), typeof(IServiceScopeFactory), typeof(IServiceScope), typeof(ActivatorUtilities), typeof(ServiceProviderServiceExtensions)];
        Assert.All(five, static t => Assert.True(PortRules.IsN01Locator(TypeId.Of(t)), t.Name));
        Assert.False(PortRules.IsN01Locator(TypeId.Of(typeof(IServiceCollection)))); // every registration class names it
    }

    // ---------- M23 ----------

    [Fact]
    public void M23_every_override_of_a_save_is_reported()
    {
        Assert.Equal(["SaveChanges()", "SaveChanges(System.Boolean)", "SaveChangesAsync(System.Boolean, System.Threading.CancellationToken)", "SaveChangesAsync(System.Threading.CancellationToken)"],
            PortRules.SaveOverrides(fixture.With("OverridesEverySave")).Select(static v => v.Split(" overrides ")[1]).Order(StringComparer.Ordinal));
        AssertReported("OverridesASaveInAnOwnBase", PortRules.SaveOverrides(fixture.With("OverridesASaveInAnOwnBase")), "Base overrides SaveChangesAsync");
    }

    // ---------- helpers ----------

    private static void AssertReported(string name, IEnumerable<string> violations, params string[] expected)
    {
        var found = violations.ToList();
        Assert.Contains(found, v => expected.All(e => v.Contains(e, StringComparison.Ordinal)));
        Assert.All(found, v => Assert.Contains($".Cases.{name}.", v, StringComparison.Ordinal));
    }

    private static void AssertNone(IEnumerable<string> violations) => Assert.True(violations.ToList() is [], string.Join(Environment.NewLine, violations));
}
