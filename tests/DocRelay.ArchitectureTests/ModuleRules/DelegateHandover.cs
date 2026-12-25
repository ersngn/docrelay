using System.Reflection.Emit;

namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>
/// Follows a new delegate on the evaluation stack to the one call that takes it (Amendment A2.4 (e)). That call must be a member of the closed list
/// of executors. So the delegate is not kept, not used a second time and not lent; the compiler's own cache of a delegate is no such place.
/// </summary>
internal static class DelegateHandover
{
    /// <param name="method">The method that makes the delegate.</param>
    /// <param name="load">The <c>ldftn</c> of the code that reaches a port.</param>
    /// <param name="rule">Knows the executors and the types.</param>
    public static bool GoesToExecutor(MethodModel method, int load, LockOrder rule)
    {
        var body = method.Body;
        if (load + 1 >= body.Count || body[load + 1] is not { Name: "newobj", Member: { } created })
        {
            return false;
        }

        var flow = new MethodFlow(method, []);
        var stack = new Stack<bool>([true]); // whether each value is the delegate; what lay there before it is none
        var locals = new Dictionary<int, bool>();
        bool Pop() => stack.TryPop(out var isDelegate) && isDelegate;
        for (var n = load + 2; n < body.Count; n++)
        {
            var i = body[n];
            if (MethodFlow.IsNothing(i))
            {
                continue;
            }

            if (i.Name == "br" && i.Targets[0] > i.Offset)
            {
                n = flow.IndexOf(i.Targets[0]) - 1;
            }
            else if (i.Name == "dup")
            {
                stack.Push(stack.TryPeek(out var top) && top);
            }
            else if (MethodFlow.Local(i, "stloc") is { } written)
            {
                locals[written] = Pop();
            }
            else if (MethodFlow.Local(i, "ldloc") is { } read)
            {
                stack.Push(locals.GetValueOrDefault(read));
            }
            else if (MethodFlow.Local(i, "ldloca") is { } lent && locals.GetValueOrDefault(lent))
            {
                return false; // by reference it could be read or replaced
            }
            else if (i.Name is "stfld" or "stsfld")
            {
                if (!IsCompilerCache(i.Member!, rule))
                {
                    return false;
                }

                Pop();
                if (i.Name == "stfld" && Pop())
                {
                    return false;
                }
            }
            else if (i is { Name: "call" or "callvirt" or "newobj", Member: { Signature: { } signature } called })
            {
                var instance = signature.Header.IsInstance && i.Name != "newobj" ? 1 : 0;
                for (var argument = signature.ParameterTypes.Length + instance - 1; argument >= 0; argument--)
                {
                    if (Pop())
                    {
                        return argument >= instance && signature.ParameterTypes[argument - instance].Id == created.DeclaringType.Id && rule.Settings.Executes(called)
                            && !stack.Contains(true) && !locals.Any(l => l.Value && (flow.ReadsAgain(n + 1, l.Key) || body.Any(other => MethodFlow.Local(other, "ldloca") == l.Key)));
                    }
                }

                if (i.Name == "newobj" || signature.ReturnType.ToString() != "System.Void")
                {
                    stack.Push(false);
                }
            }
            else
            {
                // A branch, or an instruction without a fixed effect, cannot be followed. Any other one that takes the delegate does not hand it to
                // an executor.
                var (pops, pushes) = MethodFlow.StackEffect(i.Code);
                if (i.Code.FlowControl != FlowControl.Next || pops < 0)
                {
                    return false;
                }

                for (; pops > 0; pops--)
                {
                    if (Pop())
                    {
                        return false;
                    }
                }

                for (; pushes > 0; pushes--)
                {
                    stack.Push(false);
                }
            }
        }

        return false;
    }

    private static bool IsCompilerCache(MemberUse field, LockOrder rule) =>
        field.Name.StartsWith("<>9__", StringComparison.Ordinal) && rule.Types.Read(field.DeclaringType.Id) is { IsMadeByCompiler: true };
}
