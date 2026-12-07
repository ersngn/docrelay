using Microsoft.Extensions.Logging;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// A logger provider whose loggers throw, for every event or for one event id only: logging must never change the
/// outcome of a transaction.
/// </summary>
internal sealed class ThrowingLogs(int? eventId = null) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(eventId);

    public void Dispose()
    {
    }

    private sealed class Logger(int? eventId) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId is null || eventId == id.Id)
            {
                // Not an InvalidOperationException: the executors throw that type themselves.
                throw new InvalidProgramException("synthetic logger failure");
            }
        }
    }
}
