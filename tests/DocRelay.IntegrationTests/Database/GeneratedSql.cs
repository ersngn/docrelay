using System.Text.RegularExpressions;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// Assertions on the SQL that EF Core generates, as recorded by <see cref="CommandCapture"/> while a flow runs as the real
/// database role. Shared by the generated-SQL tests of every module.
/// </summary>
internal static partial class GeneratedSql
{
    /// <summary>The individual statements of the captured commands (a command can batch several).</summary>
    public static IEnumerable<string> Statements(IEnumerable<string> commands) =>
        commands.SelectMany(static c => c.Split(";\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>The one statement that starts with <paramref name="prefix"/>; fails when there is none or more than one.</summary>
    public static string Single(IEnumerable<string> commands, string prefix) =>
        Assert.Single(Statements(commands), s => s.StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>The column list of an INSERT statement.</summary>
    public static string[] InsertColumns(string insert) =>
        InsertList().Match(insert).Groups[1].Value.Split(',', StringSplitOptions.TrimEntries);

    /// <summary>The columns an UPDATE statement assigns.</summary>
    public static string[] SetColumns(string update) =>
        SetClause().Matches(update).Select(static m => m.Groups[1].Value).ToArray();

    public static string[] Sorted(IEnumerable<string> values) => [.. values.Order(StringComparer.Ordinal)];

    [GeneratedRegex(@"^INSERT INTO \w+\.\w+ \(([^)]*)\)", RegexOptions.CultureInvariant)]
    private static partial Regex InsertList();

    [GeneratedRegex(@"(?:SET|,)\s+(?:\w+\.)?(\w+) = ", RegexOptions.CultureInvariant)]
    private static partial Regex SetClause();
}
