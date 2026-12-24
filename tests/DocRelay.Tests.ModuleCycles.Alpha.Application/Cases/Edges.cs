using DocRelay.Tests.ModuleCycles.Beta.Contracts.Cases.Unlisted;

namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M9: an unlisted type of Beta, named in one form at a time.

    namespace AsAParameter { internal interface IUse { void Go(Extra extra); } }

    namespace AsAResult { internal interface IUse { Extra Go(); } }

    namespace AsALocal
    {
        internal static class Use
        {
            public static int Go(int rounds)
            {
                Extra? extra = null;
                for (var i = 0; i < rounds; i++)
                {
                    if (extra is not null)
                    {
                        return i;
                    }
                }

                return rounds;
            }
        }
    }

    namespace AsAField { internal sealed class Use { internal Extra? Kept; } }

    namespace AsAClosureField
    {
        internal static class Use
        {
            public static Func<bool> Go(object value)
            {
                var extra = value as Extra;
                return () => extra is null;
            }
        }
    }

    namespace AsAStateMachineField
    {
        internal static class Use
        {
            public static async Task<bool> GoAsync(object value)
            {
                var extra = value as Extra;
                await Task.Yield();
                return extra is null;
            }
        }
    }

    namespace InACast { internal static class Use { public static object Go(object value) => (Extra)value; } }

    namespace InAnIs { internal static class Use { public static bool Go(object value) => value is Extra; } }

    namespace InATypeof { internal static class Use { public static Type Go() => typeof(Extra); } }

    namespace InAnArray { internal static class Use { public static object Go() => new Extra[1]; } }

    namespace AsATypeArgument { internal static class Use { public static object Go() => new List<Extra>(); } }

    namespace InAGenericMethod { internal static class Use { public static object Go() => Array.Empty<Extra>(); } }

    namespace AsAnAttribute { [Extra] internal static class Use; }

    namespace AsAnAttributeOfAParameter { internal interface IUse { void Go([Extra] int value); } }

    namespace AsATypeArgumentOfAnAttribute { [AttributeUsage(AttributeTargets.All)] internal sealed class MarkerAttribute<T> : Attribute; [Marker<Extra>] internal static class Use; }

    namespace AsABaseType { internal sealed class Use : ExtraBase; }

    namespace AsAnInterface { internal sealed class Use : IExtra; }

    namespace AsAConstraint { internal interface IUse<T> where T : IExtra; }

    namespace AsAConstraintOfAMethod { internal interface IUse { void Go<T>() where T : IExtra; } }

    namespace InACatch
    {
        internal static class Use
        {
            public static int Go(string text)
            {
                try
                {
                    return text.Length;
                }
                catch (ExtraException)
                {
                    return 0;
                }
            }
        }
    }

    namespace AsAFunctionPointer { internal unsafe struct Use { internal delegate*<Extra?, void> Work; } }

    namespace InACallOfAFunctionPointer { internal static unsafe class Use { public static void Go(void* work) => ((delegate*<Extra?, void>)work)(null); } }

    namespace InTheSignatureOfAMember { internal static class Use { public static void Go() => Extra.Make(); } }

    namespace AsTheOwnerOfAField { internal static class Use { public static int Go(ref ExtraStruct value) => value.Value; } }
}
