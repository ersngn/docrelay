namespace DocRelay.Automation.Infrastructure.Protection;

/// <summary>The key directories this host has configured for other rings. The notification ring refuses to share one of them.</summary>
internal sealed record OtherKeyDirectories(IReadOnlyList<string> Paths)
{
    public static OtherKeyDirectories Of(IEnumerable<string?> configured) => new(configured.OfType<string>().Where(static p => !string.IsNullOrWhiteSpace(p)).ToList());
}
