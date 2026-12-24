using DocRelay.ArchitectureTests.ModuleRules;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// ARCH-C6, the lock order inside a component (ADR-019 §2.6, Amendment A2.4; matrix rows M25, M27 to M34, M47 and M48). Each case of the fixtures is
/// faulty for one reason, or correct although it looks like a faulty one.
/// <para>These tests show that the check finds what it claims to find. They do not prove that an operation is authorized, or that no deadlock can
/// occur (design §7).</para>
/// </summary>
public sealed class LockOrderTests(ModuleCycleFixture fixture, ProductionCode production)
{
    private const string Unguarded = "before it has read the answer of";
    private const string NoHandlerMethod = "is no handler method, but reaches";
    private const string NotSealedObject = "but does not derive directly from object";
    private const string StaticOrAbstract = "but is static or abstract";
    private const string NoHandlerInterface = "but implements no handler interface";
    private const string UnnamedCode = "may run code that no instruction names";
    private const string KeptDelegate = "which reaches a port, and does not hand it directly to an executor";

    // ---------- M28: order ----------

    [Theory]
    [InlineData("BeforeTheRecheck")]
    [InlineData("OnOneBranchBefore")]
    [InlineData("RecheckOnOneBranchOnly")]
    [InlineData("InOneCaseOfASwitchBefore")]
    [InlineData("InALoopBefore")]
    [InlineData("RecheckInALoopOnly")]
    [InlineData("InFinallyBefore")]
    [InlineData("InCatchBefore")]
    [InlineData("InAFilterBefore")]
    [InlineData("AfterASwallowedException")]
    public void M28_a_port_call_before_the_re_check_is_reported(string name) => AssertReported(name, $"{Unguarded} {ModuleCycleFixture.Recheck}");

    [Fact]
    public void M28_a_command_without_any_re_check_is_reported() => AssertReported("WithoutAnyRecheck", "which its class never calls");

    [Theory]
    [InlineData("EverywhereAfterTheRecheck")]
    [InlineData("RecheckInEveryCase")]
    public void M28_the_same_places_after_the_re_check_pass(string name) => AssertPasses(name);

    // ---------- M29: place ----------

    [Theory]
    [InlineData("InAStaticHelper", StaticOrAbstract)]
    [InlineData("InAnInstanceHelper", NoHandlerInterface)]
    [InlineData("InANestedType", NoHandlerInterface)]
    [InlineData("InAnExtensionMethod", StaticOrAbstract)]
    [InlineData("InAPublicMethod", NoHandlerMethod)]
    [InlineData("InAnAccessor", NoHandlerMethod)]
    [InlineData("InAConstructor", NoHandlerMethod)]
    [InlineData("InAFieldInitializer", NoHandlerMethod)]
    [InlineData("InAStaticInitializer", NoHandlerMethod)]
    [InlineData("InAnOperator", NoHandlerMethod)]
    [InlineData("InAConversion", NoHandlerMethod)]
    [InlineData("InToString", NoHandlerMethod)]
    [InlineData("InDispose", "but also implements System.IDisposable")]
    [InlineData("BehindAGenericInterface", "but also implements")]
    [InlineData("BehindAnExplicitImplementation", "but also implements")]
    [InlineData("InADefaultMethod", NotSealedObject)]
    [InlineData("BehindAStaticAbstractMember", "but also implements")]
    [InlineData("BehindAFrameworkInterface", "but also implements System.Collections.Generic.IComparer`1<System.Int32>")]
    [InlineData("InABaseClass", StaticOrAbstract)]
    [InlineData("InAFileLocalClass", NoHandlerInterface)]
    [InlineData("InAModuleInitializer", StaticOrAbstract)]
    [InlineData("InAnEndpoint", StaticOrAbstract)]
    public void M29_a_port_call_outside_a_handler_method_is_reported(string name, string expected) => AssertReported(name, expected, "IQuota.ReleaseAsync");

    [Fact]
    public void M29_a_port_call_in_a_host_is_reported()
    {
        var solution = fixture.With("InAStaticHelper");
        var scope = solution.LockOrderScope(["Alpha", "Beta"]);
        var ofHost = scope.Members.Where(static t => ModuleCycleFixture.CaseOf(t) is not null).ToList();
        var report = LockOrder.Check(solution.Catalog, scope with { Members = [.. scope.Members.Except(ofHost)], Outside = [.. scope.Outside, .. ofHost] }, ModuleCycleFixture.Entry.Methods, ModuleCycleFixture.Settings());

        Assert.Contains("where no port may be called", Assert.Single(report.Violations), StringComparison.Ordinal);
    }

    // ---------- M30: handler classes and side entries ----------

    [Theory]
    [InlineData("HandlerIsOpen", "but is not sealed")]
    [InlineData("HandlerIsGeneric", "but is generic")]
    [InlineData("HandlerHasABase", NotSealedObject)]
    [InlineData("HandlerHasAnotherInterface", "but also implements")]
    [InlineData("HandlerMethodIsInherited", StaticOrAbstract)]
    [InlineData("HandlerMethodIsExplicit", Unguarded)]
    [InlineData("QueryAndCommandInOneClass", "which its class never calls")]
    public void M30_a_class_that_is_more_or_less_than_a_handler_is_reported(string name, string expected) => AssertReported(name, expected);

    [Theory]
    [InlineData("CallsAQueryHandler", "from another class")]
    [InlineData("CallsAJob", "from another class")]
    [InlineData("CallsAHandlerInterface", "enters a handler through DocRelay.BuildingBlocks.Application.Cqrs.IQueryHandler`2")]
    [InlineData("NestedTypeUsesPrivateCode", "from another class")]
    [InlineData("NestedTypeIsMarkedGenerated", "from another class")]
    [InlineData("UsesTheDispatcher", "uses the dispatcher, which only endpoints may")]
    [InlineData("InvokesAMethod", UnnamedCode + " (System.Reflection.MethodBase.Invoke)")]
    [InlineData("FindsAMemberByName", UnnamedCode + " (System.Type.GetProperty)")]
    [InlineData("ActivatesAType", UnnamedCode + " (System.Activator.CreateInstance)")]
    [InlineData("UsesDynamic", UnnamedCode + " (Microsoft.CSharp.RuntimeBinder.Binder.InvokeMember)")]
    [InlineData("CompilesAnExpression", UnnamedCode + " (System.Linq.Expressions.Expression`1.Compile)")]
    [InlineData("BuildsAnExpressionByName", UnnamedCode + " (System.Linq.Expressions.Expression.Call)")]
    [InlineData("CallsByNameOfVisualBasic", UnnamedCode + " (Microsoft.VisualBasic.Interaction.CallByName)")]
    [InlineData("CallsAFunctionPointer", UnnamedCode + " (a function pointer)")]
    [InlineData("AccessesUnsafely", UnnamedCode + " ([UnsafeAccessor])")]
    [InlineData("CastsUnsafely", UnnamedCode + " (System.Runtime.CompilerServices.Unsafe.As)")]
    [InlineData("InvokesADelegateLate", UnnamedCode + " (System.Delegate.DynamicInvoke)")]
    [InlineData("MakesADelegateFromAPointer", UnnamedCode + " (System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer)")]
    [InlineData("ImplementsAnExecutor", "implements DocRelay.BuildingBlocks.Application.Transactions.ITenantUnitOfWork, which only its owner may")]
    [InlineData("ImplementsTheRecheck", "IMembership, which only its owner may")]
    public void M30_a_side_entry_is_reported(string name, string expected) => AssertReported(name, expected);

    [Theory]
    [InlineData("HandlerMethodIsExplicitAndCorrect")]
    [InlineData("JoinsTwoValues")]
    public void M30_a_correct_handler_class_passes(string name) => AssertPasses(name);

    // ---------- M31: private code ----------

    [Theory]
    [InlineData("PrivateMethodBefore", Unguarded)]
    [InlineData("PrivateChainBefore", Unguarded)]
    [InlineData("OverloadOfTheHandlerMethodBefore", Unguarded)]
    [InlineData("GenericOverloadBefore", Unguarded)]
    [InlineData("OverloadByReferenceBefore", Unguarded)]
    [InlineData("OverloadByArrayRankBefore", Unguarded)]
    [InlineData("ConversionByResultBefore", Unguarded)]
    [InlineData("PrivateAccessorBefore", Unguarded)]
    [InlineData("LocalFunctionBefore", Unguarded)]
    [InlineData("StaticLocalFunctionBefore", Unguarded)]
    [InlineData("PrivateCodeNobodyUses", "reaches a port, but no handler method uses it")]
    [InlineData("IteratorRunsLater", "reaches a port in an iterator, which runs later")]
    [InlineData("AsyncIteratorRunsLater", "reaches a port in an iterator, which runs later")]
    [InlineData("OwnBuilderRunsLater", "in a state machine that the framework's own builders do not start")]
    public void M31_private_code_before_the_re_check_or_later_is_reported(string name, string expected) => AssertReported(name, expected);

    [Fact]
    public void M31_private_code_after_the_re_check_passes() => AssertPasses("PrivateCodeAfter");

    // ---------- M32: delegates ----------

    [Theory]
    [InlineData("KeptInALocal", KeptDelegate)]
    [InlineData("KeptInAField", KeptDelegate)]
    [InlineData("KeptInAProperty", KeptDelegate)]
    [InlineData("AddedToAnEvent", KeptDelegate)]
    [InlineData("KeptInAnArray", KeptDelegate)]
    [InlineData("KeptInAClosure", KeptDelegate)]
    [InlineData("WrappedInAnotherDelegate", KeptDelegate)]
    [InlineData("MethodGroupOfThePort", "without calling it")]
    [InlineData("InAnExpressionTree", "without calling it")]
    [InlineData("GivenToAHelper", KeptDelegate)]
    [InlineData("GivenToTheThreadPool", KeptDelegate)]
    [InlineData("GivenToAnExecutorAndKept", KeptDelegate)]
    [InlineData("BesideAnotherExecutorCall", KeptDelegate)]
    [InlineData("GivenToAnExecutorBeforeTheRecheck", Unguarded)]
    public void M32_a_delegate_that_does_not_go_directly_to_an_executor_is_reported(string name, string expected) => AssertReported(name, expected);

    [Fact]
    public void M32_a_delegate_for_an_executor_passes() => AssertPasses("GivenToAnExecutor");

    // ---------- M33: the shape of a re-check and its answer ----------

    [Theory]
    [InlineData("NamedButNotCalled")]
    [InlineData("AwaitedLater")]
    [InlineData("AwaiterAskedLater")]
    [InlineData("AskedOnlyIfCompleted")]
    [InlineData("AwaitedAsAPlainTask")]
    [InlineData("AnotherTaskAwaited")]
    [InlineData("AwaitedTogether")]
    [InlineData("AwaitedWithATimeLimit")]
    [InlineData("AwaitedThroughAnOwnExtension")]
    [InlineData("WaitedFor")]
    [InlineData("AwaitedInALaterTry")]
    [InlineData("AnswerThrownAway")]
    [InlineData("AnswerOverwritten")]
    [InlineData("AnswerOverwrittenByOut")]
    [InlineData("AnswerOverwrittenInFinally")]
    [InlineData("AnswerOnlyCopied")]
    [InlineData("AnswerPutIntoAField")]
    [InlineData("AnswerPutIntoAProperty")]
    [InlineData("AnswerPutIntoAnObject")]
    [InlineData("AnswerWrittenThroughAReference")]
    [InlineData("AnswerReadAfterThePortCall")]
    [InlineData("AnswerReadOnOneBranchOnly")]
    [InlineData("AnswerWaitsDuringThePortCall")]
    public void M33_a_re_check_in_another_shape_or_without_a_reading_is_reported(string name) => AssertReported(name, $"{Unguarded} {ModuleCycleFixture.Recheck}");

    [Theory]
    [InlineData("AnswerIsOnlyTheArgument", "CountAsync")]
    [InlineData("AnswerLeftInItsTuple", "CheckAsync")]
    public void M33_an_answer_that_only_travels_is_reported(string name, string own) => AssertReported(name, Unguarded, own: [(own, [ModuleCycleFixture.Recheck])]);

    [Fact]
    public void M33_a_direct_await_whose_answer_is_read_passes() => AssertPasses("AnswerRead", ("CheckAsync", [ModuleCycleFixture.Recheck]));

    /// <summary>
    /// A known limit (design §7): the check sees that an answer is read, not what for. Reviewers and the registering story look at that (Amendment
    /// A2.7).
    /// </summary>
    [Theory]
    [InlineData("AnswerOnlyLogged")]
    [InlineData("AnswerOnlyCollected")]
    public void M33_an_answer_that_is_only_logged_or_collected_passes_as_documented(string name) => AssertPasses(name);

    // ---------- M34: own re-check methods ----------

    [Theory]
    [InlineData("OwnRecheckWithAnOpenEnd", "GuardAsync", "can end without the answer of a re-check")]
    [InlineData("OwnRecheckCanBeOverridden", "GuardAsync", "can be overridden")]
    [InlineData("OwnRecheckGivesNoAnswer", "GuardAsync", "gives no answer")]
    [InlineData("OwnRecheckLeadsElsewhere", "GuardAsync", "can end without the answer of a re-check")]
    public void M34_an_own_method_that_is_no_re_check_is_reported(string name, string own, string expected) => AssertReported(name, expected, own: [(own, [ModuleCycleFixture.Recheck])]);

    [Fact]
    public void M34_own_re_checks_in_a_circle_are_reported() =>
        AssertReported("OwnRechecksInACircle", "leads to itself", own: [("FirstAsync", ["SecondAsync"]), ("SecondAsync", ["FirstAsync"])]);

    [Fact]
    public void M34_a_restricted_re_check_stays_restricted_behind_an_own_method()
    {
        var solution = fixture.With("RestrictedRecheckBehindAnOwnOne");
        var (accept, reserve, guard) = (Key(solution, "AcceptHandler.HandleAsync"), Key(solution, "Cases.RestrictedRecheckBehindAnOwnOne.ReserveHandler.HandleAsync"), Key(solution, "Writer.GuardAsync"));
        var violations = Check(solution, [new(accept, [guard]), new(reserve, [guard])], [new(guard, [ModuleCycleFixture.LockInvitation])], [], accept);

        Assert.Equal([$"{reserve}: is listed with {ModuleCycleFixture.LockInvitation}, which is approved for other methods only"], violations);
    }

    [Fact]
    public void M34_own_re_checks_of_every_form_pass() => AssertPasses("OwnRechecks", ("GuardAsync", [ModuleCycleFixture.Recheck]), ("CheckAsync", [ModuleCycleFixture.Recheck]),
        ("CheckNowAsync", [ModuleCycleFixture.Recheck]), ("MayAsync", [ModuleCycleFixture.Recheck]), ("GuardOwnerAsync", ["GuardAsync", "CheckAsync"]));

    // ---------- M25: rows of command handlers ----------

    [Fact]
    public void M25_only_the_exact_rows_pass()
    {
        var solution = fixture.With("OneHandler");
        var handler = Key(solution, "OneHandler.Handler.HandleAsync");
        Assert.Empty(Check(solution, [new(handler, [ModuleCycleFixture.Recheck])], [], []));

        AssertOnly("without an approved re-check, but reaches", Check(solution, [], [], []));
        AssertOnly("is listed more than once", Check(solution, [new(handler, [ModuleCycleFixture.Recheck]), new(handler, [ModuleCycleFixture.Recheck])], [], []));
        AssertOnly("is listed with nothing, which is no re-check", Check(solution, [new(handler, [])], [], []));
        AssertOnly($"is listed with {ModuleCycleFixture.RecheckNow}, which its class never calls", Check(solution, [new(handler, [ModuleCycleFixture.Recheck, ModuleCycleFixture.RecheckNow])], [], []));
    }

    [Fact]
    public void M25_a_row_for_a_method_that_reaches_no_port_is_reported()
    {
        var solution = fixture.With("HandlerWithoutAPort");
        AssertOnly("but reaches none", Check(solution, [new(Key(solution, "HandlerWithoutAPort.Handler.HandleAsync"), [ModuleCycleFixture.Recheck])], [], []));
    }

    [Fact]
    public void M25_a_store_read_is_no_re_check()
    {
        var solution = fixture.With("StoreReadAsRecheck");
        var (handler, read) = (Key(solution, "StoreReadAsRecheck.Handler.HandleAsync"), Key(solution, "IMembers.FindAsync"));
        AssertOnly($"is listed with {read}, which is no re-check", Check(solution, [new(handler, [read])], [], []));
        Assert.Contains(Check(solution, [new(handler, [read])], [new(read, [read])], []), static v => v.Contains("which is no re-check", StringComparison.Ordinal)); // also not as an own one
    }

    [Fact]
    public void M25_a_re_check_counts_only_for_the_handler_it_is_approved_for()
    {
        var two = fixture.With("TwoHandlers");
        var (accept, reserve) = (Key(two, "AcceptHandler.HandleAsync"), Key(two, "Cases.TwoHandlers.ReserveHandler.HandleAsync"));
        Assert.Empty(Check(two, [new(accept, [ModuleCycleFixture.LockInvitation]), new(reserve, [ModuleCycleFixture.Recheck])], [], [], accept));

        var other = fixture.With("RecheckOfAnotherHandler");
        var handler = Key(other, "RecheckOfAnotherHandler.Handler.HandleAsync");
        AssertOnly("which is approved for other methods only", Check(other, [new(handler, [ModuleCycleFixture.LockInvitation])], [], [], accept));
        AssertOnly("which its class never calls", Check(other, [new(handler, [ModuleCycleFixture.Recheck])], [], [], accept));
    }

    [Fact]
    public void M25_one_method_may_have_one_re_check_per_case()
    {
        var solution = fixture.With("OneRecheckPerCase");
        var handler = Key(solution, "OneRecheckPerCase.Handler.HandleAsync");
        Assert.Empty(Check(solution, [new(handler, [ModuleCycleFixture.Recheck, ModuleCycleFixture.LockInvitation])], [], [], handler));
        AssertOnly(Unguarded, Check(solution, [new(handler, [ModuleCycleFixture.Recheck])], [], [], handler));
    }

    [Fact]
    public void M25_a_replay_and_an_overload_need_rows_of_their_own()
    {
        var replay = fixture.With("ReplayCallsThePort");
        var withoutRow = Assert.Single(Check(replay, [new(Key(replay, "ReplayCallsThePort.Handler.HandleAsync"), [ModuleCycleFixture.Recheck])], [], []));
        Assert.StartsWith($"{Key(replay, "ReplayCallsThePort.Handler.ReplayAsync")}: is a command handler method without an approved re-check", withoutRow, StringComparison.Ordinal);

        var overload = fixture.With("OverloadOfTheHandlerMethod");
        withoutRow = Assert.Single(Check(overload, [new(Key(overload, "OverloadOfTheHandlerMethod.Handler.HandleAsync", "Reserve"), [ModuleCycleFixture.Recheck])], [], []));
        var (reserve, accept) = (Key(overload, "OverloadOfTheHandlerMethod.Handler.HandleAsync", "Reserve"), Key(overload, "OverloadOfTheHandlerMethod.Handler.HandleAsync", "Accept"));
        Assert.StartsWith($"{accept}: is a command handler method without an approved re-check", withoutRow, StringComparison.Ordinal);
        Assert.Collection(Check(overload, [new(accept, [ModuleCycleFixture.Recheck])], [], []), // the row of the one never serves the other
            v => Assert.StartsWith($"{accept}: reaches ", v, StringComparison.Ordinal),
            v => Assert.StartsWith($"{reserve}: is a command handler method without an approved re-check", v, StringComparison.Ordinal));
    }

    // ---------- M47: exceptions ----------

    [Fact]
    public void M47_only_the_exact_exception_of_a_job_passes()
    {
        var solution = fixture.With("OneJob");
        var job = Key(solution, "OneJob.Job.ApplyAsync", "JobRow");
        var exact = new JobExceptionRow(job, ModuleCycleFixture.ReleaseByKey, "it gives back what a finished run holds");
        Assert.Empty(Check(solution, [], [], [exact]));

        AssertOnly("without exactly one exception", Check(solution, [], [], []));
        AssertOnly("OneJob.Job.ApplyAsync(", Check(solution, [], [], [exact with { Method = Key(solution, "OneJob.Job.ApplyAsync", "Int32") }])); // another overload
        AssertOnly("OneJob.Job.ApplyAsync(", Check(solution, [], [], [exact with { PortMember = ModuleCycleFixture.ReleaseByKey.Replace("System.String", "System.Int32", StringComparison.Ordinal) }])); // another overload of the port member
        AssertOnly("OneJob.Job.ApplyAsync(", Check(solution, [], [], [exact with { PortMember = ModuleCycleFixture.ReleaseByKey.Replace("ReleaseAsync", "ReserveAsync", StringComparison.Ordinal) }])); // another port member
        AssertOnly("without a reason", Check(solution, [], [], [exact with { Reason = " " }]));
        AssertOnly("without exactly one exception", Check(solution, [], [], [exact, exact]));
        Assert.Contains(Check(fixture.With("HandlerWithoutAPort"), [], [], [exact]), static v => v.EndsWith("that nothing uses", StringComparison.Ordinal));
    }

    [Fact]
    public void M47_the_method_of_an_external_job_needs_an_exception_too()
    {
        var solution = fixture.With("OneExternalJob");
        var record = Key(solution, "OneExternalJob.Job.RecordAsync");
        Assert.Empty(Check(solution, [], [], [new(record, ModuleCycleFixture.ReleaseByKey, "it records what an external step has done")]));
        AssertOnly("without exactly one exception", Check(solution, [], [], []));
        AssertOnly("without exactly one exception", Check(solution, [], [], [new(Key(solution, "OneExternalJob.Job.PrepareAsync"), ModuleCycleFixture.ReleaseByKey, "the other method of the class")]));
    }

    [Fact]
    public void M47_an_authorizer_and_an_event_handler_need_no_row() => Assert.Empty(Check(fixture.With("HandlersThatNeedNoRow"), [], [], []));

    [Theory]
    [InlineData("WithoutAnyRecheck", "Handler.HandleAsync", "is a command handler method without an approved re-check")]
    [InlineData("InAnInstanceHelper", "Helper.GoAsync", NoHandlerInterface)]
    [InlineData("InAnEndpoint", "Endpoints.Map", StaticOrAbstract)]
    public void M47_nothing_but_a_job_can_have_an_exception(string name, string method, string expected)
    {
        var solution = fixture.With(name);
        var ports = new[] { "ReserveAsync(System.Int32,", "ReleaseAsync(System.Int32," }.Select(p => solution.Types.Single(static t => t.Name == "IQuota").Methods.Select(static m => m.Key).Single(k => k.Contains(p, StringComparison.Ordinal)));
        var violations = Check(solution, [], [], [.. ports.Select(p => new JobExceptionRow(Key(solution, $"{name}.{method}"), p, "a reason"))]);

        Assert.Contains(violations, v => v.Contains(expected, StringComparison.Ordinal));
        Assert.Equal(2, violations.Count(static v => v.EndsWith("that nothing uses", StringComparison.Ordinal)));
    }

    [Fact]
    public void M47_a_query_handler_needs_no_exception_and_cannot_have_one()
    {
        var solution = fixture.With();
        var look = Key(solution, "Alpha.Application.LookHandler.HandleAsync");
        Assert.EndsWith("that nothing uses", Assert.Single(Check(solution, [], [], [new(look, ModuleCycleFixture.ReleaseByKey, "a reason")])), StringComparison.Ordinal);
    }

    [Fact]
    public void M47_an_exception_never_covers_a_command_that_shares_the_code_of_a_job()
    {
        var solution = fixture.With("JobAndCommandShareCode");
        var (command, job) = (Key(solution, "JobAndCommandShareCode.Handler.HandleAsync"), Key(solution, "JobAndCommandShareCode.Handler.ApplyAsync"));
        var violations = Check(solution, [new(command, [ModuleCycleFixture.Recheck])], [], [new(job, ModuleCycleFixture.ReleaseByKey, "a reason")]);

        Assert.Equal([$"{command}: reaches {ModuleCycleFixture.ReleaseByKey} {Unguarded} {ModuleCycleFixture.Recheck}"], violations);
    }

    // ---------- M48: what cannot be resolved ----------

    [Fact]
    public void M48_a_port_call_that_the_walk_does_not_reach_counts_as_unguarded() => AssertReported("BehindAFalseConstant", Unguarded);

    [Theory]
    [InlineData("PrivateMethodIsMissing", "LostAsync", "which was not found")]
    [InlineData("HandlerMethodIsMissing", "HandleAsync", "ICommandHandler`2<DocRelay.Tests.ModuleCycles.Alpha.Application.Reserve,System.Boolean>.HandleAsync was not found")]
    public void M48_a_method_that_the_model_lacks_is_reported(string name, string missing, string expected)
    {
        var solution = fixture.Changed(assemblies =>
        {
            foreach (var type in assemblies.SelectMany(static a => a.Types).Where(t => ModuleCycleFixture.CaseOf(t) == name))
            {
                type.Methods.RemoveAll(m => m.Name == missing);
            }
        }, name);

        var violations = Check(solution, ApprovedRows(solution, []), [], []);
        Assert.Contains(violations, v => v.Contains(expected, StringComparison.Ordinal));
    }

    // ---------- M27: real code ----------

    /// <summary>
    /// (a) The whole rule on the places that name a port of another module today, each module as a member of a made-up component of all modules. The rule
    /// binds nobody outside a component, so the test looks at these places only: a new place in another story does not concern it.
    /// </summary>
    [Fact]
    public void M27_of_the_real_port_calls_only_the_two_known_places_in_templates_are_reported()
    {
        const string templates = "DocRelay.Templates.Application.Templates.";
        var correct = new[]
        {
            ("Billing", "DocRelay.Billing.Application.Trials.TrialProvisioningHandler"), ("Billing", "DocRelay.Billing.Application.Subscriptions.BillingReadAuthorizer"),
            ("Contacts", "DocRelay.Contacts.Application.Contacts.ContactAuthorizer"), ("Workspaces", "DocRelay.Workspaces.Application.Activity.ListActivityHandler"),
        };
        foreach (var (module, type) in correct)
        {
            Assert.DoesNotContain(WithRealPorts(module), v => v.StartsWith(type, StringComparison.Ordinal));
        }

        // Nothing changes for Templates while it is in no component; the story that registers it moves both calls into handler classes (design T7).
        var found = WithRealPorts("Templates");
        Assert.Contains(found, static v => v.StartsWith($"{templates}TemplateMembershipLookup: names DocRelay.Workspaces.Contracts.IWorkspaceAccessQuery.FindForCurrentUserAsync(", StringComparison.Ordinal));
        Assert.Contains(found, static v => v.StartsWith($"{templates}TemplateAuthorizer.MayWriteAsync(", StringComparison.Ordinal) && v.Contains(NoHandlerMethod, StringComparison.Ordinal));
        Assert.Contains(found, static v => v.StartsWith($"{templates}LoadTemplateVersionHandler", StringComparison.Ordinal) && v.Contains($"enters {templates}TemplateAuthorizer.MayWriteAsync(", StringComparison.Ordinal));
        Assert.DoesNotContain(found, static v => v.StartsWith($"{templates}TemplateAuthorizer.AuthorizeAsync", StringComparison.Ordinal) || v.StartsWith($"{templates}TemplateWriter", StringComparison.Ordinal));

        // The helpers that the compiler writes into Automation and Identity are no way to run unnamed code.
        Assert.DoesNotContain(DependencyRules.Modules.SelectMany(WithRealPorts), static v => v.Contains("<PrivateImplementationDetails>", StringComparison.Ordinal));

        IReadOnlyList<string> WithRealPorts(string module)
        {
            var solution = production.Solution;
            return Approved(solution, new LockOrderScope([.. solution.TypesOf(module)], [.. solution.Types.Where(t => solution.ModuleOf(t) is null)], solution.ModuleOf,
                (type, member) => solution.IsContracts(member.DeclaringType.Id.Assembly) && solution.ModuleOf(member.DeclaringType.Id.Assembly) != solution.ModuleOf(type)
                    && solution.Catalog.Read(member.DeclaringType.Id) is { IsInterface: true }), module).Violations;
        }
    }

    /// <summary>
    /// (b) The order only, with the modules' own stores, writers and outbox in the place of foreign ports: every command handler of today that re-checks
    /// passes. The writers are no handler classes, so the place rule is left out here. Lock calls of the stores are left out, because ADR-023 decision 5 puts
    /// the registry lock before the membership lock.
    /// </summary>
    [Theory]
    [InlineData("Contacts", "DocRelay.Contacts.Application.Contacts.", new[] { "ArchiveContactHandler", "CreateContactHandler", "RestoreContactHandler", "UpdateContactHandler" })]
    [InlineData("Templates", "DocRelay.Templates.Application.Templates.", new[]
    {
        "ArchiveTemplateHandler", "CreateTemplateDraftHandler", "CreateTemplateHandler", "DuplicateTemplateHandler", "PublishTemplateHandler", "ReplaceTemplateFieldsHandler", "UpdateTemplateMetadataHandler",
    })]
    [InlineData("Workspaces", "DocRelay.Workspaces.Application.Workspaces.", new[] { "UpdateWorkspaceHandler", "UpdateWorkspaceSettingsHandler" })]
    public void M27_a_real_command_handler_re_checks_before_it_writes(string module, string space, string[] handlers)
    {
        var report = WithOwnStores(module);
        foreach (var handler in handlers)
        {
            Assert.Contains(report.CommandMethods, m => m.StartsWith($"{space}{handler}.HandleAsync(", StringComparison.Ordinal)); // the check sees its writes
            Assert.DoesNotContain(report.Violations, v => v.StartsWith($"{space}{handler}.", StringComparison.Ordinal) && OfTheOrder(v));
        }

        Assert.DoesNotContain(report.Violations, static v => v.Contains("is listed as an own re-check", StringComparison.Ordinal));
    }

    /// <summary>It creates the workspace, so there is no membership yet: the check finds the one handler without a re-check.</summary>
    [Fact]
    public void M27_the_handler_that_creates_a_workspace_is_reported() =>
        Assert.Contains(WithOwnStores("Workspaces").Violations, static v => v.StartsWith("DocRelay.Workspaces.Application.Bootstrap.CreateWorkspaceHandler.HandleAsync(", StringComparison.Ordinal) && OfTheOrder(v));

    private static bool OfTheOrder(string violation) => violation.Contains(Unguarded, StringComparison.Ordinal) || violation.Contains("is listed", StringComparison.Ordinal);

    private LockOrderReport WithOwnStores(string module)
    {
        var solution = production.Solution;
        return Approved(solution, new LockOrderScope([.. solution.TypesOf(module)], [], solution.ModuleOf, static (_, member) => Writes(member)), module);

        static bool Writes(MemberUse member)
        {
            var type = member.Owner[(member.Owner.LastIndexOf('.') + 1)..];
            return member.Name.EndsWith("Async", StringComparison.Ordinal) && !member.Name.StartsWith("Lock", StringComparison.Ordinal)
                && ((type.StartsWith('I') && type.EndsWith("Store", StringComparison.Ordinal)) || type == "IOutbox"
                    || (type is "ContactWriter" or "TemplateWriter" && member.Name is "AuditAsync" or "ChangeAsync"));
        }
    }

    /// <summary>The closed list names real members, and nobody but the owner implements them.</summary>
    [Fact]
    public void The_closed_list_of_re_checks_names_two_real_members()
    {
        var members = production.Solution.Types.Where(static t => t.IsInterface).SelectMany(static t => t.Methods).Select(static m => m.Key).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(2, LockOrderSettings.Production.Rechecks.Count);
        Assert.All(LockOrderSettings.Production.Rechecks, r => Assert.Contains(r.Member, members));
        Assert.All(LockOrderSettings.Production.Rechecks, static r => Assert.Null(r.OnlyFor));
    }

    // ---------- helpers ----------

    /// <summary>The report names the case and nothing else, and every case has the reason that is expected.</summary>
    private void AssertReported(string name, string expected, string? port = null, params (string Method, string[] LeadsTo)[] own)
    {
        var solution = fixture.With(name);
        var rows = OwnRows(solution, own);
        var violations = Check(solution, ApprovedRows(solution, rows), rows, []);

        Assert.Contains(violations, v => v.Contains(expected, StringComparison.Ordinal) && (port is null || v.Contains(port, StringComparison.Ordinal)));
        Assert.All(violations, v => Assert.Contains($".Cases.{name}.", v, StringComparison.Ordinal));
    }

    private void AssertPasses(string name, params (string Method, string[] LeadsTo)[] own)
    {
        var solution = fixture.With(name);
        var rows = OwnRows(solution, own);
        var commands = ApprovedRows(solution, rows);
        Assert.NotEmpty(commands);
        Assert.Empty(Check(solution, commands, rows, []));
    }

    /// <summary>The expected reason is among the violations, and all of them name the case.</summary>
    private static void AssertOnly(string expected, IReadOnlyList<string> violations)
    {
        Assert.Contains(violations, v => v.Contains(expected, StringComparison.Ordinal));
        Assert.All(violations, static v => Assert.Contains(".Cases.", v, StringComparison.Ordinal));
    }

    /// <summary>The correct part with its entry, together with the rows of a case.</summary>
    private static IReadOnlyList<string> Check(CompiledSolution solution, IReadOnlyList<CommandHandlerRow> commands, IReadOnlyList<OwnRecheckRow> own, IReadOnlyList<JobExceptionRow> jobs, params string[] mayLockTheInvitation)
    {
        var correct = ModuleCycleFixture.Entry.Methods;
        return LockOrder.Check(solution.Catalog, solution.LockOrderScope(["Alpha", "Beta"]), new([.. correct.CommandHandlers, .. commands], own, [.. correct.JobExceptions, .. jobs]),
            ModuleCycleFixture.Settings(mayLockTheInvitation)).Violations;
    }

    /// <summary>
    /// Approves for each command handler method of a case the own re-check methods and the membership re-checks that its class names, or the usual
    /// one if it names none.
    /// </summary>
    private static List<CommandHandlerRow> ApprovedRows(CompiledSolution solution, IReadOnlyList<OwnRecheckRow> own)
    {
        var known = ModuleCycleFixture.Entry.Methods;
        var methods = solution.Types.SelectMany(static t => t.Methods).Where(static m => m.Body.Count > 0).ToList();
        var rows = new List<CommandHandlerRow>();
        foreach (var method in LockOrder.Check(solution.Catalog, solution.LockOrderScope(["Alpha", "Beta"]), known, ModuleCycleFixture.Settings()).CommandMethods.Except(known.CommandHandlers.Select(static r => r.Method)))
        {
            var type = methods.Single(m => m.Key == method).Type;
            var named = methods.Where(m => m.Type.Source == type).SelectMany(static m => m.Body).Where(static i => i.NamesMethod).Select(static i => i.Member!.Key).ToHashSet(StringComparer.Ordinal);
            string[] approved = [.. own.Select(static r => r.Method).Concat([ModuleCycleFixture.Recheck, ModuleCycleFixture.RecheckNow]).Where(named.Contains)];
            rows.Add(new(method, approved.Length > 0 ? approved : [ModuleCycleFixture.Recheck]));
        }

        return rows;
    }

    /// <summary>Own re-check methods by their short names; what they lead to is one of them or a member of the closed list.</summary>
    private static List<OwnRecheckRow> OwnRows(CompiledSolution solution, IReadOnlyList<(string Method, string[] LeadsTo)> own) =>
        [.. own.Select(o => new OwnRecheckRow(KeyOfCase(solution, o.Method), [.. o.LeadsTo.Select(l => l.Contains('(', StringComparison.Ordinal) ? l : KeyOfCase(solution, l))]))];

    private static string KeyOfCase(CompiledSolution solution, string method) =>
        solution.Types.Where(static t => ModuleCycleFixture.CaseOf(t) is not null && !t.IsMadeByCompiler).SelectMany(static t => t.Methods).Single(m => m.Name == method).Key;

    private static string Key(CompiledSolution solution, string method, string parameter = "") =>
        solution.Types.SelectMany(static t => t.Methods).Single(m => m.ToString().EndsWith($".{method}", StringComparison.Ordinal) && m.Signature.ParameterTypes.Any(p => p.ToString().EndsWith(parameter, StringComparison.Ordinal))).Key;

    /// <summary>The report on real code, with every command handler method approved for the re-check of its module.</summary>
    private static LockOrderReport Approved(CompiledSolution solution, LockOrderScope scope, string module)
    {
        var (guard, membershipLock) = (LockOrderSettings.Production.Rechecks[0].Member, LockOrderSettings.Production.Rechecks[1].Member);
        var own = module is "Contacts" or "Templates" ? new[] { new OwnRecheckRow(Key(solution, $"{module[..^1]}Writer.GuardAsync"), [guard]) } : [];
        var recheck = module == "Workspaces" ? membershipLock : own is [var row] ? row.Method : guard;
        var reached = LockOrder.Check(solution.Catalog, scope, new([], own, []), LockOrderSettings.Production);
        return LockOrder.Check(solution.Catalog, scope, new([.. reached.CommandMethods.Select(m => new CommandHandlerRow(m, [recheck]))], own, [.. reached.JobCalls.Select(static j => new JobExceptionRow(j.Method, j.PortMember, "measured"))]),
            LockOrderSettings.Production);
    }
}
