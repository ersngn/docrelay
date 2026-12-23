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

    /// <summary>Whether the directory still holds the key of a payload, under the framework's documented file name.</summary>
    public static bool HoldsKeyOf(byte[] payload, string directory) =>
        InvitationPayloadFormat.KeyIdOf(payload) is { } id && File.Exists(Path.Combine(directory, $"key-{id:D}.xml"));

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
