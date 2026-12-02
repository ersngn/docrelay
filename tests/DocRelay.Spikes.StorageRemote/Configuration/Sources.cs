namespace DocRelay.Spikes.StorageRemote.Configuration;

/// <summary>Read access to environment variables. Implementations never log values.</summary>
public interface IEnvironmentSource
{
    string? Get(string name);

    /// <summary>Variable names only (no values), used to detect endpoint-override prefixes.</summary>
    IEnumerable<string> Names();
}

/// <summary>Reads files the operator named explicitly (run configuration, manifest). Never ~/.aws.</summary>
public interface IFileSource
{
    bool Exists(string path);

    string ReadAllText(string path);
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class ProcessEnvironmentSource : IEnvironmentSource
{
    public string? Get(string name) => Environment.GetEnvironmentVariable(name);

    public IEnumerable<string> Names() =>
        Environment.GetEnvironmentVariables().Keys.Cast<object>().Select(k => k.ToString() ?? string.Empty).ToList();
}

public sealed class OperatorFileSource : IFileSource
{
    public bool Exists(string path) => File.Exists(path);

    public string ReadAllText(string path)
    {
        // Defence in depth: the harness reads only operator-named JSON files, never AWS configuration or caches.
        var full = Path.GetFullPath(path);
        if (full.Replace('\\', '/').Contains("/.aws/", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Refusing to read a file under an .aws directory.");
        }

        return File.ReadAllText(full);
    }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
