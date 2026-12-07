using System.Text;
using System.Text.RegularExpressions;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The fixed names of the tenant model and the validation of schema identifiers. Schema DDL (schemas, row-level security,
/// policies, grants) is not rendered here: it lives in versioned, hash-pinned migration scripts
/// (<see cref="MigrationScripts"/>), and its outcome is pinned by the test-owned catalog expectations.
/// </summary>
public static partial class TenantSql
{
    /// <summary>Transaction-local setting carrying the verified workspace id.</summary>
    public const string WorkspaceSetting = "app.workspace_id";

    public const string WorkspaceIdColumn = "workspace_id";

    /// <summary>The product workspace registry (ADR-015 §1): every tenant table references it.</summary>
    public const string RegistrySchema = "workspace";

    public const string RegistryTable = "workspaces";

    // DocRelay objects never live in these schemas.
    private static readonly HashSet<string> ReservedNames = new(StringComparer.Ordinal) { "public", "information_schema" };

    /// <summary>Returns the quoted identifier, or throws for a name that is not a plain lowercase PostgreSQL identifier.</summary>
    public static string Identifier(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!SafeIdentifier().IsMatch(name) || name.StartsWith("pg_", StringComparison.Ordinal)
            || ReservedNames.Contains(name) || Encoding.UTF8.GetByteCount(name) > 63)
        {
            throw new ArgumentException(
                $"'{name}' is not an allowed identifier (lowercase [a-z_][a-z0-9_]*, max 63 bytes, no pg_ prefix, not public/information_schema).",
                nameof(name));
        }

        return $"\"{name}\"";
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeIdentifier();
}
