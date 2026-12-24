using System.Collections.Immutable;

namespace DocRelay.Tests.ModuleCycles.Beta.Contracts.Cases
{
    // Used by the cases of Alpha.

    namespace DerivesFromATypeOfBeta { public record Open; }

    namespace Unlisted
    {
        /// <summary>Types that the entry does not allow, one for each form in which code can name a type (matrix row M9).</summary>
        public sealed class Extra
        {
            public int Value;

            public static Extra Make() => new();
        }

        public struct ExtraStruct
        {
            public int Value;
        }

        public interface IExtra;

        public class ExtraBase;

        public sealed class ExtraException : Exception;

        [AttributeUsage(AttributeTargets.All)]
        public sealed class ExtraAttribute : Attribute;
    }

    namespace SecondEvent
    {
        public sealed record BetaClosed(Guid Id, ClosedBy By)
        {
            public const string Name = "beta.closed";

            public const int SchemaVersion = 1;
        }

        /// <summary>In the public surface of this event only.</summary>
        public sealed record ClosedBy(Guid UserId);
    }

    namespace KindsOfTypes
    {
        /// <summary>Matrix row M11: what is a port, an event, or neither.</summary>
        public interface IListed
        {
            Task<InSurface> FindAsync(CancellationToken cancellationToken);
        }

        public sealed record InSurface(Deeper Next);

        public sealed record Deeper(int Value);

        public sealed record Outside(int Value);

        public abstract record HasAnOpenSubtype;

        public record OpenSubtype : HasAnOpenSubtype;

        public sealed record EventWithoutAName(Guid Id)
        {
            public const int SchemaVersion = 1;
        }

        public sealed record EventWithoutAVersion(Guid Id)
        {
            public const string Name = "beta.unversioned";
        }

        public record OpenEvent(Guid Id)
        {
            public const string Name = "beta.open";

            public const int SchemaVersion = 1;
        }

        public sealed record CorrectEvent(Guid Id, InEvent Part)
        {
            public const string Name = "beta.correct";

            public const int SchemaVersion = 1;
        }

        public sealed record InEvent(int Value);
    }

    // Matrix row M35: one case for each form that ADR-019 §2.4 forbids.

    namespace StaticFieldThatChanges { public static class Bad { public static int Count; } }

    namespace StaticFieldWithAList { public static class Bad { public static readonly List<int> Items = []; } }

    namespace StaticPropertyWithASetter { public static class Bad { public static int Count { get; set; } } }

    namespace StaticListOfAnotherType { public static class Bad { public static IReadOnlyList<Uri> Items => []; } }

    namespace StaticMethod { public static class Bad { public static int Go(int value) => value; } }

    namespace LambdaCache { public sealed record Bad(int Value) { public int Go(ImmutableArray<int> values) => values.Count(static v => v > 1); } }

    namespace DelegateProperty { public sealed record Bad(Action Work); }

    namespace DelegateParameter { public interface IBad { Task RunAsync(Func<Task> work); } }

    namespace AnyDelegateParameter { public interface IBad { Task RunAsync(Delegate work); } }

    namespace PredicateParameter { public interface IBad { Task RunAsync(Predicate<int> work); } }

    namespace ComparisonParameter { public interface IBad { Task RunAsync(Comparison<int> work); } }

    namespace EventHandlerParameter { public interface IBad { Task RunAsync(EventHandler work); } }

    namespace DelegateInAnArray { public interface IBad { Task RunAsync(ImmutableArray<Func<Task>> work); } }

    namespace DelegateInAPlainArray { public interface IBad { Task RunAsync(Func<Task>[] work); } }

    namespace DelegateInAResult { public interface IBad { Task<Func<Task>> FindAsync(); } }

    namespace Event { public interface IBad { event EventHandler Changed; } }

    namespace ObjectParameter { public interface IBad { Task RunAsync(object value); } }

    namespace DynamicParameter { public interface IBad { Task RunAsync(dynamic value); } }

    namespace ObjectProperty { public sealed record Bad(object Value); }

    namespace InterfaceMethodWithABody { public interface IBad { int Go() => 1; } }

    namespace StaticVirtualMethodWithABody { public interface IBad { static virtual int Go() => 1; } }

    namespace ExtensionMethod { public static class Bad { public static int Twice(this int value) => value * 2; } }

    namespace EnumerableParameter { public interface IBad { Task RunAsync(IEnumerable<int> values); } }

    namespace ReadOnlyListParameter { public interface IBad { Task RunAsync(IReadOnlyList<int> values); } }

    namespace OwnInterfaceParameter { public interface IBad { Task RunAsync(IQuota quota); } }

    namespace InterfaceInAResult { public interface IBad { Task<IReadOnlyList<int>> ListAsync(); } }

    namespace InterfaceAsAResult { public interface IBad { IReadOnlyList<int> List(); } }

    namespace InterfaceProperty { public sealed record Bad(IReadOnlyList<int> Items); }

    namespace OpenClass { public class Bad; }

    namespace OpenRecord { public record Bad(int Value); }

    namespace OpenSubtype { public abstract record Good; public record Bad : Good; }

    namespace GenericMethod { public interface IBad { Task RunAsync<T>(T values) where T : IEnumerable<int>; } }

    namespace GenericType { public sealed record Bad<T>(T Value); }

    namespace InheritsAnInterface { public interface IBad : IAsyncDisposable; }

    namespace EverythingThatIsAllowed
    {
        /// <summary>
        /// Correct: an exception class as a parameter, arrays, tasks, value types, an own state that is computed, and a class that overrides what
        /// <c>object</c> declares.
        /// </summary>
        public interface IGood
        {
            Task<ImmutableArray<Row>> ListAsync(Row[] rows, ImmutableArray<int> ids, InvalidOperationException reason, CancellationToken cancellationToken);

            ValueTask<int?> CountAsync(ReadOnlyMemory<byte> bytes, (int From, int To) range);
        }

        public sealed record Row(int Id, string Name, DateTimeOffset At)
        {
            public const string Prefix = "row";

            public bool IsFirst => Id == 1;
        }

        public sealed class Value(int number)
        {
            private static readonly int Zero = 0;

            public static Value None { get; } = new(0);

            public static IReadOnlyList<Value> All => [None];

            public override string ToString() => number.ToString();

            public override bool Equals(object? obj) => obj is Value && number >= Zero;

            public override int GetHashCode() => number;
        }
    }
}
