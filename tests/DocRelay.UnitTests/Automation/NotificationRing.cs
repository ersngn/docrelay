using System.Xml.Linq;
using DocRelay.Automation.Application.Invitations;
using DocRelay.Automation.Application.Invitations.Delivery;
using DocRelay.Automation.Infrastructure.Protection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocRelay.UnitTests.Automation;

/// <summary>Throwaway key directories, and both sides of the notification ring as the hosts compose them.</summary>
internal sealed class NotificationRing : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("docrelay-notification-ring-");
    private readonly List<IDisposable> _owned = [];

    public EventLog Log { get; } = new();

    public MovableClock Clock { get; } = new();

    public string Directory_(string name) => _root.CreateSubdirectory(name).FullName;

    public string Path_(string name) => Path.Combine(_root.FullName, name);

    public InvitationPayloadProtector Producer(string? directory, string? generateKeys = "true", params string?[] others) =>
        new(Options.Create(new NotificationProtectionOptions { KeyDirectory = directory, GenerateKeys = generateKeys }), OtherKeyDirectories.Of(others), Clock, Log.For<InvitationPayloadProtector>());

    public InvitationPayloadReader Reader(string? directory, params string?[] others)
    {
        var reader = new InvitationPayloadReader(Options.Create(new NotificationProtectionOptions { KeyDirectory = directory, GenerateKeys = "true" }), OtherKeyDirectories.Of(others), Clock,
            Log.For<InvitationPayloadReader>());
        _owned.Add(reader);
        return reader;
    }

    /// <summary>Revokes every key the directory holds now, as an operator does after a leak.</summary>
    public static void RevokeKeys(string directory)
    {
        using var services = new ServiceCollection().AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(directory))
            .SetApplicationName(InvitationPayloadFormat.ApplicationName).Services.BuildServiceProvider();
        var keys = services.GetRequiredService<IKeyManager>();
        foreach (var key in keys.GetAllKeys())
        {
            keys.RevokeKey(key.KeyId, "test");
        }
    }

    /// <summary>A key with chosen times. The framework always stamps the creation with today; a key that has been active for long was also created long ago.</summary>
    public static void AddKey(string directory, TimeSpan activated, TimeSpan expires, bool revoked = false)
    {
        using var services = new ServiceCollection().AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(directory))
            .SetApplicationName(InvitationPayloadFormat.ApplicationName).Services.BuildServiceProvider();
        var keys = services.GetRequiredService<IKeyManager>();
        var key = keys.CreateNewKey(DateTimeOffset.UtcNow + activated, DateTimeOffset.UtcNow + expires);
        var file = Path.Combine(directory, $"key-{key.KeyId:D}.xml");
        var xml = XElement.Load(file);
        xml.Element("creationDate")!.Value = xml.Element("activationDate")!.Value;
        xml.Save(file);
        if (revoked)
        {
            keys.RevokeKey(key.KeyId, "test");
        }
    }

    public static StoredInvitation Stored(byte[] payload, InvitationContent content, NotificationBinding binding) =>
        new(binding, content.RecipientEmail, content.Locale, content.ExpiresAt, payload);

    public void Dispose()
    {
        _owned.ForEach(static d => d.Dispose());
        _root.Delete(recursive: true);
    }

    /// <summary>Wall clock and monotonic time that move together, starting now: the framework compares key times with the real clock.</summary>
    internal sealed class MovableClock : TimeProvider
    {
        private TimeSpan _moved;

        public void Advance(TimeSpan by) => _moved += by;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _moved;

        public override long GetTimestamp() => base.GetTimestamp() + (long)(_moved.TotalSeconds * TimestampFrequency);
    }

    /// <summary>Every event of every level, as text.</summary>
    internal sealed class EventLog
    {
        public List<(int Id, LogLevel Level, string Text)> Events { get; } = [];

        public ILogger<T> For<T>() => new Logger<T>(new Factory(this));

        private sealed class Factory(EventLog log) : ILoggerFactory, ILogger
        {
            public void AddProvider(ILoggerProvider provider)
            {
            }

            public ILogger CreateLogger(string categoryName) => this;

            public void Dispose()
            {
            }

            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                log.Events.Add((eventId.Id, logLevel, formatter(state, exception) + exception));
        }
    }
}
