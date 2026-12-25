namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>What the lock-order check looks at.</summary>
/// <param name="Members">The types of the component's modules.</param>
/// <param name="Outside">The types of the hosts and of BuildingBlocks.</param>
/// <param name="ModuleOf">The module that a type belongs to; null for the others.</param>
/// <param name="IsPort">Whether code of a type names a member of another member's port. The rule itself decides which re-checks are none.</param>
internal sealed record LockOrderScope(IReadOnlyList<TypeModel> Members, IReadOnlyList<TypeModel> Outside, Func<TypeModel, string?> ModuleOf, Func<TypeModel, MemberUse, bool> IsPort);

/// <param name="Violations">Sorted; empty means that the rule holds.</param>
/// <param name="CommandMethods">Every command handler method that reaches a port.</param>
/// <param name="JobCalls">Every job handler method with each port member it reaches.</param>
/// <param name="PortCalls">How many instructions of the members name a port: a control against a check that sees nothing.</param>
internal sealed record LockOrderReport(
    IReadOnlyList<string> Violations, IReadOnlyList<string> CommandMethods, IReadOnlyList<(string Method, string PortMember)> JobCalls, int PortCalls);

/// <summary>
/// The lock order inside a component (ARCH-C6, ADR-019 §2.6, Amendment A2.4). It refuses instead of follows: an instruction that names a member of
/// another member's port stands only in a handler class, in code that nothing else can enter. There, every path of a command handler method passes a
/// re-check approved for this method, and reads its answer, before the port call.
/// <para>What it cannot see stands in §7 of the design note. It sees that an answer is read, not that it is respected, and it proves neither
/// authorization nor the absence of deadlocks.</para>
/// </summary>
internal sealed class LockOrder
{
    /// <summary>
    /// Members of <c>Type</c> and <c>System.Reflection</c> that give a type, its name, or a member that a token names. Every other one could find or
    /// run code by name.
    /// </summary>
    private static readonly HashSet<string> HarmlessReflection = new(StringComparer.Ordinal)
    {
        "System.Type.GetTypeFromHandle", "System.Type.op_Equality", "System.Type.op_Inequality", "System.Type.get_Assembly", "System.Type.get_FullName",
        "System.Reflection.MemberInfo.get_Name", "System.Reflection.MethodBase.GetMethodFromHandle", "System.Reflection.FieldInfo.GetFieldFromHandle",
        "System.Reflection.Assembly.GetManifestResourceStream",
    };

    private readonly TypeCatalog _types;
    private readonly LockOrderScope _scope;
    private readonly LockOrderRows _rows;
    private readonly LockOrderSettings _settings;
    private readonly List<MethodModel> _code;
    private readonly SortedSet<string> _violations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FinalRecheck> _finals;
    private readonly Dictionary<string, OwnRecheckRow> _ownRechecks;
    private readonly Dictionary<MethodModel, OwnRecheckRow> _ownBodies = [];
    private readonly HashSet<string> _leadToRestricted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _verified = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypeModel> _reaching = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<CommandHandlerRow>> _openRows;
    private readonly List<JobExceptionRow> _openExceptions;
    private readonly List<string> _commandMethods = [];
    private readonly List<(string, string)> _jobCalls = [];

    private LockOrder(TypeCatalog types, LockOrderScope scope, LockOrderRows rows, LockOrderSettings settings)
    {
        (_types, _scope, _rows, _settings) = (types, scope, rows, settings);
        _code = [.. scope.Members.SelectMany(static t => t.Methods).Where(static m => m.Body.Count > 0)];
        _finals = settings.Rechecks.ToDictionary(static r => r.Member, StringComparer.Ordinal);
        _ownRechecks = rows.OwnRechecks.GroupBy(static r => r.Method, StringComparer.Ordinal).ToDictionary(static g => g.Key, static g => g.First(), StringComparer.Ordinal);
        _openRows = rows.CommandHandlers.GroupBy(static r => r.Method, StringComparer.Ordinal).ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.Ordinal);
        _openExceptions = [.. rows.JobExceptions];
        foreach (var method in _code.Where(m => _ownRechecks.ContainsKey(m.Key)))
        {
            _ownBodies[BodyOf(method)] = _ownRechecks[method.Key];
        }

        while (_ownBodies.FirstOrDefault(o => !_leadToRestricted.Contains(o.Value.Method) && o.Key.Body.Any(i => i.NamesMethod && IsRestricted(o.Key, i))).Value is { } leading)
        {
            _leadToRestricted.Add(leading.Method);
        }
    }

    public static LockOrderReport Check(TypeCatalog types, LockOrderScope scope, LockOrderRows rows, LockOrderSettings settings) => new LockOrder(types, scope, rows, settings).Run();

    private LockOrderReport Run()
    {
        foreach (var method in _scope.Outside.SelectMany(static t => t.Methods).Where(m => m.Body.Any(i => IsPort(m, i))))
        {
            Report(method.Key, $"names {Ports([method])} in {method.Type.Assembly}, where no port may be called");
        }

        CheckTrustedInterfaces();
        foreach (var row in _rows.OwnRechecks)
        {
            Verify(row.Method, []);
        }

        foreach (var type in _code.Where(m => m.Body.Any(i => IsPort(m, i))).Select(static m => m.Type.Source).Distinct().ToList())
        {
            CheckClass(type);
        }

        CheckSideEntries();
        foreach (var row in _openRows.Keys)
        {
            Report(row, "is listed as a command handler method that reaches a port, but reaches none");
        }

        foreach (var row in _openExceptions)
        {
            Report(row.Method, $"has an exception for {row.PortMember} that nothing uses");
        }

        var named = _rows.CommandHandlers.SelectMany(static r => r.Rechecks).Concat(_rows.OwnRechecks.SelectMany(static r => r.LeadsTo.Where(l => l != r.Method))).ToHashSet(StringComparer.Ordinal);
        foreach (var row in _rows.OwnRechecks.Where(r => !named.Contains(r.Method)))
        {
            Report(row.Method, "is listed as an own re-check that no row uses");
        }

        foreach (var row in _rows.JobExceptions.Where(static r => string.IsNullOrWhiteSpace(r.Reason)))
        {
            Report(row.Method, $"has an exception for {row.PortMember} without a reason");
        }

        return new LockOrderReport([.. _violations], _commandMethods, _jobCalls, _code.Sum(m => m.Body.Count(i => IsPort(m, i))));
    }

    // ---------- 1. place ----------

    private void CheckClass(TypeModel type)
    {
        var code = _code.Where(m => m.Type.Source == type).ToList();
        if (WhyNoHandlerClass(type) is { } why)
        {
            Report(type.FullName, $"names {Ports(code)}, but {why}");
            foreach (var method in code.Where(m => m.Body.Any(i => IsPort(m, i))))
            {
                _reaching[method.Key] = type;
            }

            return;
        }

        var handler = new HandlerClass(this, type, code);
        var reached = handler.Reach(static (_, _) => false);
        foreach (var method in reached.Keys)
        {
            _reaching[method.Key] = type;
        }

        foreach (var (method, ports) in reached)
        {
            if (handler.InterfacesOf(method) is { Count: > 0 } interfaces)
            {
                CheckHandlerMethod(handler, method, interfaces, ports);
            }
            else if (method.Type == type && !HandlerClass.IsPrivate(method))
            {
                Report(method.Key, $"is no handler method, but reaches {List(ports)}");
            }
            else if (!handler.IsUsed(method))
            {
                Report(method.Key, "reaches a port, but no handler method uses it");
            }
        }

        handler.CheckDelegates(reached);
        handler.CheckRunsWhenCalled(reached);
    }

    private string? WhyNoHandlerClass(TypeModel type) =>
        type.IsInterface || type.BaseType?.Id.FullName != "System.Object" ? "does not derive directly from object"
        : type.IsAbstract ? "is static or abstract"
        : !type.IsSealed ? "is not sealed"
        : type.FullName.Contains('`') ? "is generic"
        : type.Interfaces.Count == 0 ? "implements no handler interface"
        : type.Interfaces.FirstOrDefault(i => !_settings.IsHandler(i.Id)) is { } other ? $"also implements {other}"
        : null;

    private void CheckHandlerMethod(HandlerClass handler, MethodModel method, IReadOnlySet<TypeId> interfaces, IReadOnlySet<string> ports)
    {
        if (interfaces.Overlaps(_settings.CommandHandlers))
        {
            _commandMethods.Add(method.Key);
            CheckCommandMethod(handler, method, ports);
        }
        else if (interfaces.Overlaps(_settings.JobHandlers))
        {
            foreach (var port in ports)
            {
                _jobCalls.Add((method.Key, port));
                if (_openExceptions.RemoveAll(x => x.Method == method.Key && x.PortMember == port) != 1)
                {
                    Report(method.Key, $"is a job handler method without exactly one exception for {port}");
                }
            }
        }
    }

    // ---------- 2. order ----------

    private void CheckCommandMethod(HandlerClass handler, MethodModel method, IReadOnlySet<string> ports)
    {
        if (!_openRows.Remove(method.Key, out var rows))
        {
            Report(method.Key, $"is a command handler method without an approved re-check, but reaches {List(ports)}");
            return;
        }

        if (rows is not [var row])
        {
            Report(method.Key, "is listed more than once");
            return;
        }

        if (row.Rechecks.Count == 0 || row.Rechecks.Any(r => !_finals.ContainsKey(r) && !_verified.ContainsKey(r)))
        {
            Report(method.Key, $"is listed with {List(row.Rechecks.Where(r => !_finals.ContainsKey(r) && !_verified.ContainsKey(r)).DefaultIfEmpty("nothing"))}, which is no re-check");
            return;
        }

        var approved = row.Rechecks.SelectMany(r => _verified.GetValueOrDefault(r) ?? [r]).ToHashSet(StringComparer.Ordinal);
        if (approved.Where(_finals.ContainsKey).FirstOrDefault(r => _finals[r].OnlyFor is { } only && !only.Contains(method.Key)) is { } foreign)
        {
            Report(method.Key, $"is listed with {foreign}, which is approved for other methods only");
            return;
        }

        if (row.Rechecks.FirstOrDefault(r => !handler.Names(r)) is { } idle)
        {
            Report(method.Key, $"is listed with {idle}, which its class never calls");
            return;
        }

        // In the handler's own code only the listed re-checks count; inside an own re-check method those that it leads to.
        var before = handler.Reach((place, i) => row.Rechecks.Contains(i.Member!.Key)
            || (approved.Contains(place.Key) && _ownRechecks.TryGetValue(place.Key, out var own) && own.LeadsTo.Contains(i.Member!.Key)));
        if (before.TryGetValue(method, out var unguarded))
        {
            Report(method.Key, $"reaches {List(unguarded)} before it has read the answer of {string.Join(" or ", row.Rechecks)}");
        }
    }

    // ---------- 3. re-checks ----------

    /// <summary>
    /// An own re-check method: one body that cannot be overridden, an answer as its result, and each normal end after the answer of a re-check it is
    /// listed with. One may lead to another, without a circle.
    /// </summary>
    private bool Verify(string own, IReadOnlyList<string> askedBy)
    {
        if (_verified.ContainsKey(own))
        {
            return true;
        }

        var why = askedBy.Contains(own) ? "leads to itself" : WhyNoRecheck(own, [.. askedBy, own]);
        if (why is not null)
        {
            Report(own, $"is listed as an own re-check, but {why}");
            return false;
        }

        _verified[own] = [own, .. _ownRechecks[own].LeadsTo.SelectMany(r => _finals.ContainsKey(r) ? [r] : _verified[r])];
        return true;
    }

    private string? WhyNoRecheck(string own, IReadOnlyList<string> askedBy)
    {
        var leadsTo = _ownRechecks[own].LeadsTo;
        if (_code.Where(m => m.Key == own).ToList() is not [var method])
        {
            return "is no single method of the module";
        }

        if (leadsTo.Count == 0 || leadsTo.FirstOrDefault(r => !_finals.ContainsKey(r) && !_ownRechecks.ContainsKey(r)) is not null)
        {
            return "does not lead to a re-check of the closed list";
        }

        if (method.IsVirtual && !method.Flags.HasFlag(System.Reflection.MethodAttributes.Final) && !method.Type.IsSealed)
        {
            return "can be overridden";
        }

        if (!AwaitShape.Answers(method.Signature.ReturnType))
        {
            return "gives no answer";
        }

        if (leadsTo.Where(r => !_finals.ContainsKey(r)).Any(r => !Verify(r, askedBy)))
        {
            return "leads to one that is none";
        }

        var body = BodyOf(method);
        if (leadsTo.FirstOrDefault(r => !body.Body.Any(i => i.NamesMethod && i.Member!.Key == r)) is { } idle)
        {
            return $"never calls {idle}";
        }

        bool IsEnd(Instruction i) => body == method ? i.Name == "ret" : i.Member?.Name == "SetResult" && AwaitShape.IsFrameworkBuilder(i);
        return HandlerClass.IsIterator(body) || !body.Body.Any(IsEnd)
            || new MethodFlow(body, _code.Where(m => m.Type.Source == method.Type.Source)).ReachedBefore(i => leadsTo.Contains(i.Member!.Key), IsEnd, static _ => false).Count > 0
                ? "can end without the answer of a re-check"
                : null;
    }

    /// <summary>The body that does the work: the state machine of an async method, otherwise the method itself.</summary>
    private MethodModel BodyOf(MethodModel method) => _code.FirstOrDefault(m => HandlerClass.IsStateMachine(m) && HandlerClass.StartOf(m, _code) == method) ?? method;

    /// <summary>
    /// The rule trusts executors and re-checks by their interface, so only their owners implement them: BuildingBlocks, and the module that declares
    /// the re-check.
    /// </summary>
    private void CheckTrustedInterfaces()
    {
        var executors = _settings.Executors.Select(static e => e.Type).ToHashSet();
        foreach (var type in _scope.Members.Concat(_scope.Outside).Where(static t => !t.IsInterface && !t.Assembly.Name.StartsWith("DocRelay.BuildingBlocks", StringComparison.Ordinal)))
        {
            foreach (var trusted in _types.Ancestors(type).Where(a => executors.Contains(a) || (IsRecheckInterface(a) && _scope.ModuleOf(_types.Read(a)!) != _scope.ModuleOf(type))))
            {
                Report(type.FullName, $"implements {trusted}, which only its owner may");
            }
        }

        bool IsRecheckInterface(TypeId id) => _types.Read(id) is { IsInterface: true } && _finals.Keys.Any(f => f.StartsWith($"{id}.", StringComparison.Ordinal));
    }

    // ---------- 4. side entries ----------

    private void CheckSideEntries()
    {
        foreach (var method in _code)
        {
            foreach (var i in method.Body)
            {
                if (RunsUnnamedCode(method, i) is { } how)
                {
                    Report(method.Key, $"may run code that no instruction names ({how})");
                }

                if (!i.NamesMethod)
                {
                    continue;
                }

                if (_reaching.TryGetValue(i.Member!.Key, out var owner) && method.Type.Source != owner)
                {
                    Report(method.Key, $"enters {i.Member!.Key} from another class");
                }

                if (_settings.IsHandler(i.Member!.DeclaringType.Id))
                {
                    Report(method.Key, $"enters a handler through {i.Member.DeclaringType}");
                }

                if (_settings.Dispatchers.Contains(i.Member.DeclaringType.Id) && !method.Type.Assembly.Name.EndsWith(".Endpoints", StringComparison.Ordinal))
                {
                    Report(method.Key, "uses the dispatcher, which only endpoints may");
                }
            }
        }

        foreach (var method in _scope.Members.SelectMany(static t => t.Methods).Where(static m => m.Attributes.Contains("System.Runtime.CompilerServices.UnsafeAccessorAttribute")))
        {
            Report(method.Key, "may run code that no instruction names ([UnsafeAccessor])");
        }
    }

    private static string? RunsUnnamedCode(MethodModel method, Instruction i)
    {
        if (i.Name == "calli")
        {
            return "a function pointer";
        }

        if (!i.NamesMethod)
        {
            return null;
        }

        var (type, name) = (i.Member!.Owner, i.Member.Name);
        var unnamed = type switch
        {
            "System.Type" => !HarmlessReflection.Contains($"{type}.{name}"),
            "System.Activator" or "System.RuntimeMethodHandle" => true,
            // The compiler uses it in its own helpers. No source code can write the name of their type.
            "System.Runtime.CompilerServices.Unsafe" => !method.Type.Name.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal),
            "System.Delegate" => name is "DynamicInvoke" or "CreateDelegate" or "get_Method",
            "System.Linq.Expressions.LambdaExpression" or "System.Linq.Expressions.Expression`1" => name == "Compile",
            "System.Linq.Expressions.Expression" => name is "Call" or "Property" or "Field" or "PropertyOrField"
                && i.Member.Signature!.Value.ParameterTypes.Any(static p => p.Id.FullName == "System.String"),
            "System.Runtime.InteropServices.Marshal" => name.Contains("FunctionPointer", StringComparison.Ordinal),
            _ => (type.StartsWith("System.Reflection.", StringComparison.Ordinal) && !HarmlessReflection.Contains($"{type}.{name}"))
                || type.StartsWith("Microsoft.VisualBasic.", StringComparison.Ordinal)
                || type.StartsWith("Microsoft.CSharp.RuntimeBinder.", StringComparison.Ordinal)
                || type.StartsWith("System.Runtime.CompilerServices.CallSite", StringComparison.Ordinal),
        };
        return unnamed ? $"{type}.{name}" : null;
    }

    // ---------- shared with HandlerClass ----------

    public LockOrderSettings Settings => _settings;

    public TypeCatalog Types => _types;

    /// <summary>
    /// Whether an instruction names a member of another member's port. A re-check of the closed list is none. One that is approved for single methods only is
    /// none for them alone (invariant I-7): <see cref="HandlerClass.Reach"/> leaves it out where a row approves it, and the own method that is listed with it
    /// may call it. Everywhere else it is a port call like any other, and so is a call of such an own method.
    /// </summary>
    public bool IsPort(MethodModel body, Instruction i) => i.NamesMethod && (IsRestricted(body, i)
        ? !(i.Name is "call" or "callvirt" && _ownBodies.TryGetValue(body, out var own) && own.LeadsTo.Contains(i.Member!.Key))
        : _scope.IsPort(body.Type, i.Member!) && !_finals.ContainsKey(i.Member!.Key));

    /// <summary>A re-check of another member that is approved for single methods only, or an own method that leads to one.</summary>
    private bool IsRestricted(MethodModel body, Instruction i) => _leadToRestricted.Contains(i.Member!.Key)
        || (_finals.TryGetValue(i.Member.Key, out var final) && final.OnlyFor is not null && _scope.IsPort(body.Type, i.Member));

    public void Report(string where, string what) => _violations.Add($"{where}: {what}");

    private string Ports(IEnumerable<MethodModel> code) => List(code.SelectMany(m => m.Body.Where(i => IsPort(m, i))).Select(static i => i.Member!.Key).Distinct());

    private static string List(IEnumerable<string> names) => string.Join(", ", names.Order(StringComparer.Ordinal));
}
