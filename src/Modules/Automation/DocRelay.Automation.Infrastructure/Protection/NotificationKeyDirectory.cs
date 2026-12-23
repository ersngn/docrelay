using System.Xml.Linq;

namespace DocRelay.Automation.Infrastructure.Protection;

/// <summary>Whether a configured directory may hold the notification ring.</summary>
internal static class NotificationKeyDirectory
{
    private const string Setting = NotificationProtectionOptions.SectionName + ":" + nameof(NotificationProtectionOptions.KeyDirectory);

    public const string Missing = Setting + " (missing or not an existing absolute path)";
    public const string Shared = Setting + " (also configured for another key ring)";
    public const string Unusable = Setting + " (no usable key)";

    /// <summary>Why the directory cannot be used, naming the setting and never its value; null when it can. The directory must exist already: Data
    /// Protection would create a mistyped path and silently start a new, unshared ring there.</summary>
    public static string? Problem(string? directory, OtherKeyDirectories others)
    {
        ArgumentNullException.ThrowIfNull(others);
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
        {
            return Missing;
        }

        try
        {
            var resolved = Resolve(directory);
            // Case never distinguishes two rings: where it could, the operator picks a clearer name.
            return others.Paths.Any(other => string.Equals(Resolve(other), resolved, StringComparison.OrdinalIgnoreCase)) ? Shared : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Missing;
        }
    }

    /// <summary>
    /// Whether the key that encrypted a payload is still in the directory and has not ended (ADR-015 A8.5): the one rule for a usable ring on both sides. The framework alone does not keep it:
    /// it goes on with a key from memory, and when a ring holds no current key it falls back to an older one, ended or not. It never takes a revoked key. The names and the form of its key files
    /// are documented. Throws what reading the file throws; the callers treat that as "not usable".
    /// </summary>
    public static bool HoldsCurrentKeyOf(byte[] payload, string directory, DateTimeOffset now)
    {
        if (InvitationPayloadFormat.KeyIdOf(payload) is not { } id || Path.Combine(directory, $"key-{id:D}.xml") is var file && !File.Exists(file))
        {
            return false;
        }

        return (DateTimeOffset?)XElement.Load(file).Element("expirationDate") > now;
    }

    /// <summary>The path with every symbolic link in it followed, so that two names of one directory compare equal.</summary>
    private static string Resolve(string path)
    {
        var full = Path.GetFullPath(path);
        var resolved = Path.GetPathRoot(full)!; // a full path has a root
        foreach (var part in full[resolved.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = new DirectoryInfo(Path.Combine(resolved, part));
            resolved = next.LinkTarget is not null && next.ResolveLinkTarget(returnFinalTarget: true) is { } target ? Resolve(target.FullName) : next.FullName;
        }

        return Path.TrimEndingDirectorySeparator(resolved);
    }
}
