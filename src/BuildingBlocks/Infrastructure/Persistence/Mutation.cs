namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>NEVER MERGE. A switch for planted defects on the mutation branch (P1-D.2 negative controls on PostgreSQL).</summary>
internal static class Mutation
{
    private static readonly AsyncLocal<string?> Current = new();

    internal static string? Active
    {
        get => Current.Value;
        set => Current.Value = value;
    }

    internal static bool Is(string name) => Current.Value == name;
}
