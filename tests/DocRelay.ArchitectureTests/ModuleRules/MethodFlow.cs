using System.Collections.Immutable;
using System.Reflection.Emit;
using System.Reflection.Metadata;

namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>
/// The control flow of one compiled method (ADR-019 §2.6, Amendment A2.4 (b) and (d)): which instructions a walk from its start reaches before a re-check was
/// passed and its answer read. Whatever is in doubt counts as reached.
/// </summary>
internal sealed class MethodFlow
{
    private readonly MethodModel _method;
    private readonly List<Instruction> _body;
    private readonly Dictionary<int, int> _indexes;
    private readonly int? _stateLocal;
    private readonly HashSet<string> _unsure;

    /// <param name="method">The method to walk through.</param>
    /// <param name="ofClass">All code of its class: a lambda or local function can write a variable that it shares with this method.</param>
    public MethodFlow(MethodModel method, IEnumerable<MethodModel> ofClass)
    {
        _method = method;
        _body = method.Body;
        _indexes = _body.Select(static (i, n) => (i.Offset, n)).ToDictionary(static x => x.Offset, static x => x.n);

        // The local variable into which an async method loads its state at the start.
        var load = method.Name == "MoveNext" ? _body.FindIndex(static i => i.Name == "ldfld" && i.Member!.Name == "<>1__state") : -1;
        _stateLocal = load >= 0 ? Local(_body[load + 1], "stloc") : null;

        // An answer is never sure in a variable that a finally block writes, because it runs on every way out, or that other code of the class writes.
        var inFinally = method.Regions.Where(static r => r.Kind == ExceptionRegionKind.Finally).SelectMany(r => _body.Where(r.Handles)).Select(static i => PlaceWritten(i) ?? PlaceLent(i));
        var elsewhere = ofClass.Where(m => m != method).SelectMany(static m => m.Body).Select(static i => SharedPlace(i, "stfld") ?? SharedPlace(i, "ldflda"));
        _unsure = [.. inFinally.Concat(elsewhere).OfType<string>()];
    }

    /// <summary>Every target that the walk reaches at all.</summary>
    public HashSet<Instruction> Reached(Func<Instruction, bool> target) => ReachedBefore(static _ => false, target, static _ => false);

    /// <summary>
    /// Every target that some path reaches before it has passed a re-check and read its answer. <paramref name="leadsToPort"/> tells which targets are port
    /// calls, or calls of own code that reaches one: they do not read the answer "before the port call", even if the answer is their argument.
    /// </summary>
    public HashSet<Instruction> ReachedBefore(Func<Instruction, bool> recheck, Func<Instruction, bool> target, Func<Instruction, bool> leadsToPort)
    {
        var found = new HashSet<Instruction>();
        var seen = new HashSet<int>();
        var pending = new Stack<int>([0]);
        while (pending.TryPop(out var n))
        {
            if (n >= _body.Count || !seen.Add(n))
            {
                continue;
            }

            Push(pending, Handlers(_body[n]));
            if (target(_body[n]))
            {
                found.Add(_body[n]);
            }

            if (AwaitShape.After(_method, n, recheck, _indexes) is not { } passed)
            {
                Push(pending, Next(n));
            }
            else if (passed.Answer is { } answer)
            {
                found.UnionWith(ReachedUnread(answer, recheck, target, leadsToPort));
            }
        }

        return found;
    }

    /// <summary>Whether a local variable is read on some path from an instruction before it is written again.</summary>
    public bool ReadsAgain(int from, int local)
    {
        var seen = new HashSet<int>();
        var pending = new Stack<int>([from]);
        while (pending.TryPop(out var n))
        {
            if (n >= _body.Count || !seen.Add(n))
            {
                continue;
            }

            var i = _body[n];
            if ((Local(i, "ldloc") ?? Local(i, "ldloca")) == local)
            {
                return true;
            }

            if (Local(i, "stloc") != local)
            {
                Push(pending, Handlers(i));
                Push(pending, i.Targets.Select(t => _indexes[t]));
                if (FallsThrough(i))
                {
                    pending.Push(n + 1);
                }
            }
        }

        return false;
    }

    public int IndexOf(int offset) => _indexes[offset];

    // ---------- the walk ----------

    private IEnumerable<int> Next(int n)
    {
        var i = _body[n];
        if (_stateLocal is { } state && Local(i, "ldloc") == state && DecideForInitialState(n) is { } only)
        {
            return [only];
        }

        // The compiler's helper for a switch expression without a match does not return.
        if (i.Member is { } helper && helper.Owner.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal) && helper.Name.StartsWith("Throw", StringComparison.Ordinal))
        {
            return [];
        }

        var targets = i.Targets.Select(t => _indexes[t]);
        return FallsThrough(i) ? targets.Append(n + 1) : targets;
    }

    /// <summary>Any instruction in a protected block can throw, a re-check included. So its handlers and filters are paths.</summary>
    private IEnumerable<int> Handlers(Instruction i) => _method.Regions.Where(r => r.Protects(i))
        .SelectMany(r => r.Kind == ExceptionRegionKind.Filter ? new[] { r.HandlerStart, r.FilterStart } : [r.HandlerStart]).Select(o => _indexes[o]);

    private static bool FallsThrough(Instruction i) => i.Code.FlowControl is not (FlowControl.Branch or FlowControl.Return or FlowControl.Throw);

    private static void Push(Stack<int> pending, IEnumerable<int> more)
    {
        foreach (var n in more)
        {
            pending.Push(n);
        }
    }

    /// <summary>
    /// Where a jump on the state of an async method goes at the start, when the state is -1 (Amendment A2.4 (d)). The jumps to resume points belong
    /// to states that only an earlier suspension on the same path can have set. A jump that cannot be evaluated counts as both ways.
    /// </summary>
    private int? DecideForInitialState(int n)
    {
        var stack = new Stack<int>([-1]);
        for (var k = n + 1; k < _body.Count; k++)
        {
            var i = _body[k];
            if (IsNothing(i))
            {
                continue;
            }

            if (Constant(i) is { } constant)
            {
                stack.Push((int)constant);
            }
            else if (i.Name is "sub" or "add" && stack.Count > 1)
            {
                var (right, left) = (stack.Pop(), stack.Pop());
                stack.Push(i.Name == "sub" ? left - right : left + right);
            }
            else if (i.Name == "switch")
            {
                var value = (uint)stack.Pop();
                return value < i.Targets.Length ? _indexes[i.Targets[(int)value]] : k + 1;
            }
            else if (i.Name is "brfalse" or "brtrue")
            {
                return (stack.Pop() == 0) == (i.Name == "brfalse") ? _indexes[i.Targets[0]] : k + 1;
            }
            else
            {
                return stack.Count == 2 && i.Targets.Length == 1 && Compares(i.Name, right: stack.Pop(), left: stack.Pop()) is { } jumps ? jumps ? _indexes[i.Targets[0]] : k + 1 : null;
            }
        }

        return null;
    }

    private static bool? Compares(string name, int right, int left) => name switch
    {
        "beq" => left == right,
        "bne.un" => left != right,
        "blt" => left < right,
        "ble" => left <= right,
        "bgt" => left > right,
        "bge" => left >= right,
        "blt.un" => (uint)left < (uint)right,
        "ble.un" => (uint)left <= (uint)right,
        "bgt.un" => (uint)left > (uint)right,
        "bge.un" => (uint)left >= (uint)right,
        _ => null,
    };

    // ---------- the answer of a re-check ----------

    /// <summary>
    /// The targets that are reached while no answer has been read. The answer lies on the evaluation stack at <paramref name="start"/>. It may be
    /// kept in local variables; reading any one that still holds it is enough.
    /// </summary>
    private HashSet<Instruction> ReachedUnread(int start, Func<Instruction, bool> recheck, Func<Instruction, bool> target, Func<Instruction, bool> leadsToPort)
    {
        var found = new HashSet<Instruction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<(int Index, ImmutableSortedSet<string> Places)>();
        Follow(start, ImmutableSortedSet.Create<string>(StringComparer.Ordinal));
        while (pending.TryPop(out var step))
        {
            var (n, places) = step;
            if (n >= _body.Count || !seen.Add($"{n}:{string.Join("|", places)}"))
            {
                continue;
            }

            var i = _body[n];
            Visit(i, places);
            if (AwaitShape.After(_method, n, recheck, _indexes) is { } passed)
            {
                if (passed.Answer is { } answer)
                {
                    Follow(answer, places);
                }

                continue;
            }

            if (PlaceRead(i) is { } read && places.Contains(read))
            {
                Follow(n + 1, places);
                continue;
            }

            if (PlaceLent(i) is { } lent && places.Contains(lent))
            {
                // A member of an answer that is a value type: a field goes on as the answer, a property or method without parameters reads it.
                var k = SkipNothing(n + 1);
                while (_body[k].Name == "ldflda")
                {
                    k = SkipNothing(k + 1);
                }

                if (_body[k].Name == "ldfld")
                {
                    Follow(k + 1, places);
                    continue;
                }

                if (_body[k] is { Name: "call" or "callvirt", Member.Signature: { ParameterTypes.Length: 0, Header.IsInstance: true } })
                {
                    continue;
                }

                places = places.Remove(lent); // cleared, or lent to code that may overwrite it
            }
            else if (PlaceWritten(i) is { } written)
            {
                places = places.Remove(written);
            }

            foreach (var next in Next(n))
            {
                pending.Push((next, places));
            }
        }

        return found;

        void Visit(Instruction i, ImmutableSortedSet<string> places)
        {
            foreach (var handler in Handlers(i))
            {
                pending.Push((handler, places));
            }

            if (target(i))
            {
                found.Add(i);
            }
        }

        void Follow(int from, ImmutableSortedSet<string> places)
        {
            var (reader, next, now) = Settle(from, places, Visit);
            if (reader is null)
            {
                pending.Push((next, now.Except(_unsure)));
            }
            else if (leadsToPort(reader))
            {
                found.Add(reader);
            }
        }
    }

    /// <summary>
    /// Follows an answer from the evaluation stack in a straight line until an instruction reads it, or until it is gone. A branch, a comparison and
    /// a call read it. A copy to a local variable does not. Put into a field of the source code, a property, a new object, an array or a reference,
    /// it is lost. <paramref name="passed"/> gets every instruction that the walk passes while the answer is still unread.
    /// </summary>
    private (Instruction? Reader, int Next, ImmutableSortedSet<string> Places) Settle(
        int start, ImmutableSortedSet<string> places, Action<Instruction, ImmutableSortedSet<string>> passed)
    {
        var stack = new Stack<bool>([true]); // whether each value is the answer
        bool Pop() => stack.TryPop(out var answer) && answer;
        for (var n = start; n < _body.Count; n++)
        {
            var i = _body[n];
            if (!stack.Contains(true) || (PlaceLent(i) is { } lent && places.Contains(lent)))
            {
                return (null, n, places);
            }

            if (i is { Name: "call" or "callvirt" or "newobj", Member.Signature: { } signature })
            {
                var isNew = i.Name == "newobj";
                var given = false;
                for (var left = signature.ParameterTypes.Length + (signature.Header.IsInstance && !isNew ? 1 : 0); left > 0; left--)
                {
                    given |= Pop();
                }

                if (given && !isNew && !i.Member.Name.StartsWith("set_", StringComparison.Ordinal))
                {
                    return (i, n, places);
                }

                passed(i, places); // it runs while the answer still waits
                if (isNew || signature.ReturnType.ToString() != "System.Void")
                {
                    stack.Push(false);
                }

                continue;
            }

            passed(i, places);
            if (IsNothing(i) || IsCopy(i))
            {
                continue;
            }

            if (i.Name == "br" && i.Targets[0] > i.Offset)
            {
                n = _indexes[i.Targets[0]] - 1;
            }
            else if (i.Name == "dup")
            {
                stack.Push(stack.TryPeek(out var top) && top);
            }
            else if (i.Name is "pop" or "stsfld")
            {
                Pop();
            }
            else if (i.Name is "stfld" or "stobj" || i.Name.StartsWith("stind", StringComparison.Ordinal))
            {
                var answer = Pop();
                Pop(); // the object or address
                places = Keep(i, answer);
            }
            else if (i.Name.StartsWith("stloc", StringComparison.Ordinal))
            {
                places = Keep(i, Pop());
            }
            else if (i.Name == "ldfld")
            {
                stack.Push(Pop() || (PlaceRead(i) is { } place && places.Contains(place)));
            }
            else
            {
                var (pops, pushes) = StackEffect(i.Code);
                if (pops < 0)
                {
                    return (i.Name == "ret" && Pop() ? i : null, n, places); // an answer that is returned leaves the method
                }

                for (; pops > 0; pops--)
                {
                    if (Pop())
                    {
                        return (i, n, places);
                    }
                }

                if (i.Code.FlowControl != FlowControl.Next)
                {
                    return (null, n, places);
                }

                for (; pushes > 0; pushes--)
                {
                    stack.Push(PlaceRead(i) is { } place && places.Contains(place));
                }
            }
        }

        return (null, _body.Count, places);

        ImmutableSortedSet<string> Keep(Instruction write, bool answer) =>
            PlaceWritten(write) is { } place ? answer ? places.Add(place) : places.Remove(place) : places;
    }

    // ---------- places: local variables, also those that the compiler keeps in a state machine or a closure, but no field of a type in the source ----------

    private static string? PlaceWritten(Instruction i) => Place(i, "stloc", "stfld");

    private static string? PlaceRead(Instruction i) => Place(i, "ldloc", "ldfld");

    private static string? PlaceLent(Instruction i) => Place(i, "ldloca", "ldflda");

    private static string? Place(Instruction i, string local, string field) =>
        Local(i, local) is { } index ? $"local {index}" : SharedPlace(i, field);

    private static string? SharedPlace(Instruction i, string access) =>
        i.Name == access && i.Member!.Owner.Contains("+<", StringComparison.Ordinal) ? $"field {i.Member.Owner}.{i.Member.Name}" : null;

    // ---------- instructions ----------

    /// <summary>The index of the local variable if the instruction accesses one in this way (<c>ldloc</c>, <c>ldloca</c>, <c>stloc</c>).</summary>
    public static int? Local(Instruction i, string access) =>
        i.Name == access ? (int)i.Value
        : i.Name.StartsWith(access, StringComparison.Ordinal) && i.Name[access.Length] == '.' ? i.Name[^1] - '0'
        : null;

    public static long? Constant(Instruction i) =>
        i.Name == "ldc.i4" ? i.Value
        : i.Name == "ldc.i4.m1" ? -1
        : i.Name.StartsWith("ldc.i4.", StringComparison.Ordinal) ? i.Name[^1] - '0'
        : null;

    /// <summary><c>nop</c> and the prefixes of the next instruction.</summary>
    public static bool IsNothing(Instruction i) => i.Name == "nop" || i.Code.OpCodeType == OpCodeType.Prefix;

    private int SkipNothing(int n)
    {
        while (IsNothing(_body[n]))
        {
            n++;
        }

        return n;
    }

    /// <summary>One value in, the same value in another form out.</summary>
    private static bool IsCopy(Instruction i) => i.Name is "box" or "castclass" or "isinst" or "unbox.any" or "unbox" or "ldobj"
        || i.Name.StartsWith("conv.", StringComparison.Ordinal) || i.Name.StartsWith("ldind.", StringComparison.Ordinal);

    /// <summary>How many values a simple instruction takes from and puts on the evaluation stack; -1 if that is not fixed.</summary>
    public static (int Pops, int Pushes) StackEffect(OpCode code) => (code.StackBehaviourPop switch
    {
        StackBehaviour.Pop0 => 0,
        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
        StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8
            or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
        StackBehaviour.Popi_popi_popi => 3,
        _ => -1,
    }, code.StackBehaviourPush switch
    {
        StackBehaviour.Push0 => 0,
        StackBehaviour.Push1_push1 => 2,
        _ => 1,
    });
}
