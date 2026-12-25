using Microsoft.Extensions.Logging;

namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M18: static fields that can hold code of somebody else (rule (5)).

    namespace HoldsAnyDelegate { internal sealed class Access : AccessBase { internal static Delegate? Held; } }

    namespace HoldsAMulticastDelegate { internal sealed class Access : AccessBase { internal static MulticastDelegate? Held; } }

    namespace HoldsATimerCallback { internal sealed class Access : AccessBase { internal static TimerCallback? Held; } }

    namespace HoldsAnEventHandler { internal sealed class Access : AccessBase { internal static EventHandler<EventArgs>? Held; } }

    namespace HoldsAConverter { internal sealed class Access : AccessBase { internal static Converter<int, int>? Held; } }

    namespace HoldsAnAction { internal sealed class Access : AccessBase { internal static readonly Action Held = static () => { }; } }

    namespace HoldsAnOwnDelegate { internal delegate void Own(); internal sealed class Access : AccessBase { internal static Own? Held; } }

    namespace HoldsAnInterface { internal sealed class Access : AccessBase { internal static readonly IDisposable? Held = null; } }

    namespace HoldsASetOfObjects { internal sealed class Access : AccessBase { internal static readonly IReadOnlyList<object> Held = []; } }

    namespace HoldsAnObject { internal sealed class Access : AccessBase { internal static readonly object Held = new(); } }

    namespace HoldsAVolatileAction { internal sealed class Access : AccessBase { internal static volatile Action? Held; } }

    namespace HoldsOnlyWhatIsAllowed
    {
        /// <summary>
        /// Correct: an immutable set of simple values, the callbacks of generated logging, and the compiler's caches of lambdas and method groups.
        /// </summary>
        internal sealed partial class Access(ILogger<Access> logger) : AccessBase
        {
            private static readonly IReadOnlySet<string> Names = new HashSet<string> { "a", "b" };
            private static readonly IReadOnlyDictionary<int, QuotaLevel> Levels = new Dictionary<int, QuotaLevel>();

            public IEnumerable<string> Go()
            {
                LogGo(logger, Names.Count);
                return Names.Where(static n => n.Length > Levels.Count).Select(Upper);
            }

            private static string Upper(string name) => name.ToUpperInvariant();

            [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "{Count} names")]
            private static partial void LogGo(ILogger logger, int count);
        }
    }
}
