using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace DocRelay.IntegrationTests.Database;

/// <summary>One captured log event: its id, level, rendered message, structured fields and exception object.</summary>
internal sealed record CapturedEvent(string Category, int EventId, LogLevel Level, string Message, Exception? Exception, IReadOnlyDictionary<string, string> Fields);

/// <summary>Captures structured log events. The constants are the event ids of the transaction executors: cleanup events
/// 41001 and 41002, the abandoned-work event 41003 and the outcome events 41004 and 41005.</summary>
internal sealed class EventCapture : ILoggerProvider
{
    public const int ControlCleanup = 41001;
    public const int TenantCleanup = 41002;
    public const int TenantAbandoned = 41003;
    public const int ControlOutcome = 41004;
    public const int TenantOutcome = 41005;

    /// <summary>The fields an outcome event may carry, and nothing else (the original format is the message template).</summary>
    private static readonly string[] OutcomeFields = ["Outcome", "Phase", "ErrorType", "SqlState", "Severity", "Session", "Rollback", "{OriginalFormat}"];

    public ConcurrentQueue<CapturedEvent> Events { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Events);

    public void Dispose()
    {
    }

    public IEnumerable<CapturedEvent> Of(int eventId) => Events.Where(e => e.EventId == eventId);

    /// <summary>Every event as one line of text (category, level, message, exception), for searches over the whole log.</summary>
    public IEnumerable<string> Lines => Events.Select(static e => $"{e.Category} {e.Level} {e.Message} {e.Exception}");

    /// <summary>Exactly one outcome event with this id, class and level; only the approved fields; no exception object.</summary>
    public CapturedEvent SingleOutcome(int eventId, string outcome, LogLevel level)
    {
        var logged = Assert.Single(Of(eventId));
        Assert.Equal(outcome, logged.Fields["Outcome"]);
        Assert.Equal(level, logged.Level);
        Assert.Null(logged.Exception); // the exception object (message, stack) is never logged
        Assert.Empty(logged.Fields.Keys.Except(OutcomeFields));
        return logged;
    }

    /// <summary>No event of this category (an executor's own events) contains the text: not in its message, its fields
    /// or an exception object.</summary>
    public void AssertNeverContains(string sentinel, string category)
    {
        var own = Events.Where(e => e.Category == category).ToList();
        Assert.NotEmpty(own); // otherwise the assertion would prove nothing
        Assert.All(own, e =>
        {
            Assert.DoesNotContain(sentinel, e.Message, StringComparison.OrdinalIgnoreCase);
            Assert.All(e.Fields.Values, v => Assert.DoesNotContain(sentinel, v, StringComparison.OrdinalIgnoreCase));
            Assert.Null(e.Exception);
        });
    }

    private sealed class Logger(string category, ConcurrentQueue<CapturedEvent> events) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // A logger must never throw into the code under test: a state that repeats a key keeps its last value.
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var (key, value) in pairs)
                {
                    fields[key] = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
                }
            }

            events.Enqueue(new CapturedEvent(category, eventId.Id, logLevel, formatter(state, exception), exception, fields));
        }
    }
}
