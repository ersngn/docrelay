using System.Reflection;

namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>
/// One handler class for <see cref="LockOrder"/>: its handler methods, the code that only they can enter, and what each method reaches. It never
/// leaves the class; what it cannot find is reported.
/// </summary>
internal sealed class HandlerClass
{
    private readonly LockOrder _rule;
    private readonly TypeModel _type;
    private readonly List<MethodModel> _code;
    private readonly Dictionary<MethodModel, HashSet<TypeId>> _handlers = [];
    private readonly Dictionary<MethodModel, MethodModel> _startOf;
    private readonly Dictionary<string, MethodModel> _methods;
    private readonly HashSet<MethodModel> _used = [];

    public HandlerClass(LockOrder rule, TypeModel type, List<MethodModel> code)
    {
        (_rule, _type, _code) = (rule, type, code);
        _startOf = code.Where(IsStateMachine).ToDictionary(static m => m, m => StartOf(m, code) ?? m);
        _methods = code.Select(SourceMethod).Where(static m => !IsStateMachine(m)).DistinctBy(static m => m.Key, StringComparer.Ordinal)
            .ToDictionary(static m => m.Key, StringComparer.Ordinal);
        FindHandlerMethods();
        ReportWhatIsMissing();
        FollowUse();
    }

    /// <summary>The body of an async method or an iterator, in a nested type of the compiler.</summary>
    public static bool IsStateMachine(MethodModel method) => method.Name == "MoveNext" && method.Type.IsMadeByCompiler;

    public static bool IsIterator(MethodModel method) => IsStateMachine(method)
        && method.Type.Interfaces.Select(static i => i.Id.FullName)
            .Any(static n => n.StartsWith("System.Collections.", StringComparison.Ordinal) && n.Contains("Enumerator", StringComparison.Ordinal));

    /// <summary>The method that starts a state machine: it hands it to a builder (Release) or creates it (Debug, iterators).</summary>
    public static MethodModel? StartOf(MethodModel stateMachine, IEnumerable<MethodModel> code)
    {
        var type = stateMachine.Type;
        return code.FirstOrDefault(m => m.Type != type && m.Type.Source == type.Source && m.Body.Any(i => i.Member is { } named
            && ((named.Name == "Start" && named.TypeArguments.Any(a => a.Id == type.Id)) || (i.Name == "newobj" && named.DeclaringType.Id == type.Id))));
    }

    /// <summary>Only the class itself can call it: private, or a local function or lambda, whose name no source code can write.</summary>
    public static bool IsPrivate(MethodModel method) =>
        (method.Access == MethodAttributes.Private || method.Name.StartsWith('<')) && !method.IsVirtual && method.Name is not (".ctor" or ".cctor");

    /// <summary>The handler interfaces whose members a method implements.</summary>
    public IReadOnlySet<TypeId> InterfacesOf(MethodModel method) => _handlers.GetValueOrDefault(method) ?? [];

    /// <summary>Whether a handler method uses it, directly or through other code of the class.</summary>
    public bool IsUsed(MethodModel method) => _used.Contains(method);

    public bool Names(string method) => _code.Any(m => m.Body.Any(i => i.NamesMethod && i.Member!.Key == method));

    /// <summary>
    /// For each method of the class the port members that some path reaches before a re-check was passed and its answer read.
    /// <paramref name="recheck"/> gets the method in the source and the call.
    /// </summary>
    public Dictionary<MethodModel, HashSet<string>> Reach(Func<MethodModel, Instruction, bool> recheck)
    {
        var reached = new Dictionary<MethodModel, HashSet<string>>();
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var body in _code)
            {
                var method = SourceMethod(body);
                var all = body.Body.Where(i => Leads(i).Count > 0).ToList();
                if (all.Count == 0)
                {
                    continue;
                }

                var flow = new MethodFlow(body, _code);
                IReadOnlyCollection<Instruction> unguarded = flow.ReachedBefore(i => recheck(method, i), i => Leads(i).Count > 0, i => Leads(i).Count > 0);
                if (IsIterator(body) || flow.Reached(i => Leads(i).Count > 0).Count != all.Count)
                {
                    unguarded = all; // it cannot be followed completely, so nothing in it counts as guarded
                }

                foreach (var port in unguarded.SelectMany(Leads).ToList())
                {
                    changed |= (reached.TryGetValue(method, out var known) ? known : reached[method] = new HashSet<string>(StringComparer.Ordinal)).Add(port);
                }

                // A re-check that is approved here is no port call, also one that is one for every other method.
                IReadOnlyCollection<string> Leads(Instruction i) =>
                    _rule.IsPort(body, i) && !recheck(method, i) ? [i.Member!.Key]
                    : Named(i) is { } own && own != method && reached.TryGetValue(own, out var ports) ? ports
                    : [];
            }
        }

        return reached;
    }

    /// <summary>Code that reaches a port is called, or handed as a delegate directly to an executor that runs it at once. It is never kept.</summary>
    public void CheckDelegates(Dictionary<MethodModel, HashSet<string>> reached)
    {
        foreach (var body in _code)
        {
            for (var n = 0; n < body.Body.Count; n++)
            {
                var i = body.Body[n];
                if (_rule.IsPort(body, i) && i.Name is not ("call" or "callvirt"))
                {
                    _rule.Report(SourceMethod(body).Key, $"names {i.Member!.Key} without calling it");
                }
                else if (i.Name is "ldftn" or "ldvirtftn" or "ldtoken" && Named(i) is { } target && reached.ContainsKey(target)
                    && !(i.Name == "ldftn" && DelegateHandover.GoesToExecutor(body, n, _rule)))
                {
                    _rule.Report(SourceMethod(body).Key, $"makes a delegate from {target.Key}, which reaches a port, and does not hand it directly to an executor");
                }
            }
        }
    }

    /// <summary>Code that reaches a port runs when it is called, and its caller can wait for it: no iterator, no <c>async void</c>, and no own builder.</summary>
    public void CheckRunsWhenCalled(Dictionary<MethodModel, HashSet<string>> reached)
    {
        foreach (var body in _code.Where(m => IsStateMachine(m) && reached.ContainsKey(SourceMethod(m))))
        {
            var method = SourceMethod(body);
            if (IsIterator(body))
            {
                _rule.Report(method.Key, "reaches a port in an iterator, which runs later");
            }
            else if (!method.Body.Any(static i => i.Member?.Name == "Start" && AwaitShape.IsFrameworkBuilder(i)))
            {
                _rule.Report(method.Key, "reaches a port in an async method that gives no task of the framework");
            }
        }
    }

    private MethodModel SourceMethod(MethodModel body) => _startOf.GetValueOrDefault(body) ?? body;

    private MethodModel? Named(Instruction i) => i.NamesMethod ? _methods.GetValueOrDefault(i.Member!.Key) : null;

    /// <summary>The methods that implement a member of a handler interface, explicit implementations included.</summary>
    private void FindHandlerMethods()
    {
        foreach (var implemented in _type.Interfaces)
        {
            var declared = _rule.Types.Read(implemented.Id) ?? throw new UnreadableCodeException($"{implemented} was not read");
            foreach (var member in declared.Methods.Where(static m => !m.IsStatic))
            {
                var declaredParameters = string.Join(",", member.Signature.ParameterTypes);
                var parameters = string.Join(",", member.Signature.ParameterTypes.Select(p => WithArguments(p, implemented)));
                var method = _type.Explicit
                        .FirstOrDefault(e => e.Name == member.Name && e.Interface.ToString() == implemented.ToString() && e.Parameters == declaredParameters)?.Body
                    ?? _type.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == member.Name && m.Access == MethodAttributes.Public
                        && m.Signature.GenericParameterCount == member.Signature.GenericParameterCount && string.Join(",", m.Signature.ParameterTypes) == parameters);
                if (method is null)
                {
                    _rule.Report(_type.FullName, $"the implementation of {implemented}.{member.Name} was not found");
                }
                else
                {
                    (_handlers.TryGetValue(method, out var known) ? known : _handlers[method] = []).Add(implemented.Id);
                }
            }
        }
    }

    private static TypeUse WithArguments(TypeUse type, TypeUse of) =>
        type.Shape != TypeShape.Parameter ? type with { Parts = [.. type.Parts.Select(p => WithArguments(p, of))] }
        : type.Text.StartsWith("!!", StringComparison.Ordinal) ? type
        : of.Parts[int.Parse(type.Text[1..], System.Globalization.CultureInfo.InvariantCulture)];

    /// <summary>A method of the class that is named but not found is never passed over.</summary>
    private void ReportWhatIsMissing()
    {
        var parts = _code.Select(static m => m.Type).Append(_type).Distinct().ToDictionary(static t => t.Id);
        foreach (var body in _code)
        {
            foreach (var i in body.Body.Where(i => i.NamesMethod && parts.ContainsKey(i.Member!.DeclaringType.Id) && Named(i) is null))
            {
                var parameters = string.Join(",", i.Member!.Signature!.Value.ParameterTypes);
                if (!parts[i.Member.DeclaringType.Id].Methods.Any(m => m.Name == i.Member.Name && string.Join(",", m.Signature.ParameterTypes) == parameters))
                {
                    _rule.Report(SourceMethod(body).Key, $"names {i.Member!.Key}, which was not found");
                }
            }
        }
    }

    private void FollowUse()
    {
        var pending = new Queue<MethodModel>(_handlers.Keys);
        while (pending.TryDequeue(out var method))
        {
            if (_used.Add(method))
            {
                foreach (var named in _code.Where(b => SourceMethod(b) == method).SelectMany(static b => b.Body).Select(Named).OfType<MethodModel>())
                {
                    pending.Enqueue(named);
                }
            }
        }
    }
}
