namespace DocRelay.Identity.Application;

/// <summary>NEVER MERGE. A switch for planted defects on the mutation branch (negative controls for ADR-015 A5).</summary>
public static class ConsentMutation
{
    private static readonly AsyncLocal<string?> Current = new();

    public static string? Active
    {
        get => Current.Value;
        set => Current.Value = value;
    }

    public static bool Is(string name) => Current.Value == name;
}
