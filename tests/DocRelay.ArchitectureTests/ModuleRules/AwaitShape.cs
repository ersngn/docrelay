using System.Collections.Immutable;

namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>
/// The two shapes in which a re-check counts (Amendment A2.4 (b)): the method returns its task, or awaits it directly. "Directly" is the exact
/// sequence that the compiler writes for <c>await</c>, which differs between Release and Debug. Everything else, such as a blocking wait, a later
/// <c>await</c>, <c>WhenAll</c> or <c>WaitAsync</c>, does not count.
/// </summary>
internal static class AwaitShape
{
    private const string Tasks = "System.Threading.Tasks.";
    private const string Compiler = "System.Runtime.CompilerServices.";

    /// <summary>
    /// A re-check that is passed. <paramref name="Answer"/> is where its answer lies on the evaluation stack; without one the method returns the task
    /// itself.
    /// </summary>
    public readonly record struct Passage(int? Answer);

    /// <summary>A task with a result: only that can answer.</summary>
    public static bool Answers(TypeUse returned) => returned is { Shape: TypeShape.Constructed, Id.FullName: Tasks + "Task`1" or Tasks + "ValueTask`1" };

    /// <summary>
    /// The framework's own builders of async methods that give a task. They start the state machine at once. The one of <c>async void</c> gives none, so
    /// nobody can wait for such a method.
    /// </summary>
    public static bool IsFrameworkBuilder(Instruction i) => i.Member?.Owner is Compiler + "AsyncTaskMethodBuilder" or Compiler + "AsyncTaskMethodBuilder`1"
        or Compiler + "AsyncValueTaskMethodBuilder" or Compiler + "AsyncValueTaskMethodBuilder`1" or Compiler + "PoolingAsyncValueTaskMethodBuilder"
        or Compiler + "PoolingAsyncValueTaskMethodBuilder`1";

    /// <summary>What follows the call at <paramref name="call"/>, or null if it is no re-check or stands in another shape.</summary>
    public static Passage? After(MethodModel method, int call, Func<Instruction, bool> recheck, Dictionary<int, int> indexes)
    {
        var i = method.Body[call];
        if (i.Name is not ("call" or "callvirt") || !recheck(i) || i.Member!.Signature is not { } signature || !Answers(signature.ReturnType))
        {
            return null;
        }

        var task = WithArguments(signature.ReturnType, i.Member);
        var at = new Cursor(method.Body, indexes, call + 1);
        at.PassRest();
        if (at.Is("ret"))
        {
            return method.Signature.ReturnType.ToString() == task.ToString() ? new Passage(null) : null;
        }

        if (at.Calls("newobj", Tasks + "ValueTask`1", ".ctor") && at.Parameters is [{ Id.FullName: Tasks + "Task`1" }])
        {
            // The same task, returned as a ValueTask.
            at.Move(1);
            at.PassRest();
            return at.Is("ret") && Answers(method.Signature.ReturnType) && method.Signature.ReturnType.Parts[0].ToString() == task.Parts[0].ToString() ? new Passage(null) : null;
        }

        at.PassConfigureAwait();
        return AwaitedAnswer(method, i, at);
    }

    /// <summary>GetAwaiter, IsCompleted, the wait while the task runs, and GetResult: all on one local variable that nothing else writes.</summary>
    private static Passage? AwaitedAnswer(MethodModel method, Instruction recheck, Cursor at)
    {
        if (at.Now?.Member is not { Name: "GetAwaiter", Owner: Tasks + "Task`1" or Tasks + "ValueTask`1" or Compiler + "ConfiguredTaskAwaitable`1" or Compiler + "ConfiguredValueTaskAwaitable`1" })
        {
            return null;
        }

        at.Move(1);
        at.PassNothing();
        if (at.Local("stloc") is not { } awaiter)
        {
            return null;
        }

        at.Move(1);
        at.PassNothing();
        if (at.Local("ldloca") != awaiter || at.Ahead(1)?.Member is not { Name: "get_IsCompleted" } asked)
        {
            return null;
        }

        at.Move(2);
        at.PassNops();
        if (!at.Is("brtrue") || at.Target <= at.Index)
        {
            return null;
        }

        var (wait, done) = (at.Index, at.Target);
        if (!WaitsOnlyFor(awaiter, method.Body, wait, done))
        {
            return null;
        }

        at.Index = done;
        while (at.Is("nop") || at.Is("ldarg.0"))
        {
            at.Move(1);
        }

        if (at.Local("ldloca") != awaiter || at.Ahead(1) is not { Member: { Name: "GetResult" } result } answer || result.Owner != asked.Owner || !result.Owner.Contains('`'))
        {
            return null;
        }

        // In another protected block a handler could swallow what the await throws.
        return method.Regions.All(r => r.Protects(recheck) == r.Protects(answer) && r.Handles(recheck) == r.Handles(answer)) ? new Passage(at.Index + 2) : null;
    }

    /// <summary>While the task runs, this awaiter is saved, handed to the framework's builder once, and restored from where it was saved.</summary>
    private static bool WaitsOnlyFor(int awaiter, List<Instruction> body, int from, int to)
    {
        var wait = Enumerable.Range(from, to - from).Where(n => body[n].Name != "nop").ToList();
        var handed = wait.Where(n => body[n].Member?.Name is "AwaitUnsafeOnCompleted" or "AwaitOnCompleted" && IsFrameworkBuilder(body[n])).ToList();
        var written = wait.Where(n => MethodFlow.Local(body[n], "stloc") == awaiter).ToList();
        if (handed is not [var hand] || written is not [var restore]
            || body[restore - 1] is not { Name: "ldfld", Member.Name: { } kept } || !kept.StartsWith("<>u__", StringComparison.Ordinal))
        {
            return false;
        }

        return wait.Any(n => MethodFlow.Local(body[n], "ldloc") == awaiter && body[n + 1].Name == "stfld" && body[n + 1].Member!.Name == kept)
            && Enumerable.Range(hand - 3, 3).Any(n => MethodFlow.Local(body[n], "ldloca") == awaiter);
    }

    /// <summary>The type with the type arguments that the call gives to the declaring type and to the method.</summary>
    private static TypeUse WithArguments(TypeUse type, MemberUse call)
    {
        if (type.Shape != TypeShape.Parameter)
        {
            return type with { Parts = [.. type.Parts.Select(p => WithArguments(p, call))] };
        }

        var ofMethod = type.Text.StartsWith("!!", StringComparison.Ordinal);
        var arguments = ofMethod ? call.TypeArguments : call.DeclaringType.Parts;
        var index = int.Parse(type.Text.TrimStart('!'), System.Globalization.CultureInfo.InvariantCulture);
        return index < arguments.Length ? arguments[index] : type;
    }

    /// <summary>A place in the body that moves over what does nothing.</summary>
    private sealed class Cursor(List<Instruction> body, Dictionary<int, int> indexes, int start)
    {
        public int Index { get; set; } = start;

        public Instruction? Now => Ahead(0);

        public ImmutableArray<TypeUse> Parameters => Now?.Member?.Signature?.ParameterTypes ?? [];

        public int Target => indexes[Now!.Targets[0]];

        public Instruction? Ahead(int steps) => Index + steps < body.Count ? body[Index + steps] : null;

        public void Move(int steps) => Index += steps;

        public bool Is(string name) => Now?.Name == name;

        public int? Local(string access) => Now is { } i ? MethodFlow.Local(i, access) : null;

        public bool Calls(string name, string owner, string member) => Is(name) && Now!.Member is { } m && m.Owner == owner && m.Name == member;

        public void PassNops()
        {
            while (Is("nop"))
            {
                Index++;
            }
        }

        /// <summary>A <c>nop</c>, a jump forward, and the constant jump that a Debug build writes around a switch expression.</summary>
        public void PassNothing()
        {
            for (var before = -1; before != Index;)
            {
                before = Index;
                PassNops();
                if (Is("br") && Target > Index)
                {
                    Index = Target;
                }
                else if (Now is { } i && MethodFlow.Constant(i) == 1 && Ahead(1) is { Name: "brtrue" } jump && indexes[jump.Targets[0]] > Index)
                {
                    Index = indexes[jump.Targets[0]];
                }
            }
        }

        /// <summary>The task may rest in a local variable or a field of the state machine, if it is read again at once.</summary>
        public void PassRest()
        {
            for (var before = -1; before != Index;)
            {
                before = Index;
                PassNothing();
                if (Local("stloc") is { } local)
                {
                    var back = Index;
                    Index++;
                    PassNothing();
                    if ((Local("ldloc") ?? Local("ldloca")) == local)
                    {
                        Index++;
                        PassNothing();
                    }
                    else
                    {
                        Index = back;
                        return;
                    }
                }
                else if (Is("stfld") && Now!.Member!.Name is ['<', ..] field)
                {
                    var next = Index + 1;
                    while (next < body.Count && body[next].Name == "nop")
                    {
                        next++;
                    }

                    if (next + 1 < body.Count && body[next].Name == "ldarg.0" && body[next + 1] is { Name: "ldfld" or "ldflda", Member.Name: { } read } && read == field)
                    {
                        Index = next + 2;
                        PassNothing();
                    }
                }
            }
        }

        /// <summary><c>ConfigureAwait(bool)</c>. Its argument may be a value that is only read, so that exactly one value lies above the task.</summary>
        public void PassConfigureAwait()
        {
            var above = 0;
            for (var next = Index; next < body.Count && Loaded(body[next]) is { } loaded; next++)
            {
                above += loaded;
                if (above == 1 && next + 1 < body.Count
                    && body[next + 1].Member is { Name: "ConfigureAwait", Owner: Tasks + "Task`1" or Tasks + "ValueTask`1", Signature.ParameterTypes: [{ Id.FullName: "System.Boolean" }] })
                {
                    Index = next + 2;
                    PassRest();
                    return;
                }
            }
        }

        /// <summary>How many values a plain load adds to the evaluation stack; null for any other instruction.</summary>
        private static int? Loaded(Instruction i) =>
            i.Name is "ldfld" or "nop" ? 0
            : i.Name == "ldsfld" || i.Name.StartsWith("ldarg", StringComparison.Ordinal) || MethodFlow.Local(i, "ldloc") is not null || MethodFlow.Constant(i) is not null ? 1
            : null;
    }
}
