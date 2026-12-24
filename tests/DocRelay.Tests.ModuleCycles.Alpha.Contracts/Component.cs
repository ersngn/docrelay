namespace DocRelay.Tests.ModuleCycles.Alpha.Contracts;

/// <summary>The correct part: a port of Alpha, which Beta uses.</summary>
public interface IAlphaAccess
{
    Task<AlphaState?> FindAsync(Guid id, CancellationToken cancellationToken);
}

public sealed record AlphaState(Guid Id, AlphaKind Kind)
{
    public bool IsOpen => Kind != AlphaKind.Closed;
}

/// <summary>A closed set, like <c>EntitlementDimension</c>. The computed list brings the compiler's list type into this assembly.</summary>
public sealed class AlphaKind
{
    private AlphaKind(string name) => Name = name;

    public string Name { get; }

    public static AlphaKind Open { get; } = new("open");

    public static AlphaKind Closed { get; } = new("closed");

    public static IReadOnlyList<AlphaKind> All => [Open, Closed];
}
