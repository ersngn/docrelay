using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Versioned, migration-specific SQL for PostgreSQL DDL that EF Core cannot model (RLS, policies, grants, trigger
/// functions). Each script is an embedded resource of the module assembly, named
/// <c>{Module}/Migrations/{migration id}/{script}</c>, and each migration pins the SHA-256 of every script it runs, so an
/// applied migration can never silently run different SQL. Loading is deterministic and fails closed: a missing
/// resource, a hash mismatch, a byte-order mark or invalid UTF-8 throws. No file system or network access.
/// </summary>
public static class MigrationScripts
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string Load(Assembly assembly, string resourceName, string sha256)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Migration script '{resourceName}' is not embedded in {assembly.GetName().Name}.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(actual, sha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Migration script '{resourceName}' does not match the SHA-256 pinned by its migration.");
        }

        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            throw new InvalidOperationException($"Migration script '{resourceName}' starts with a byte-order mark; scripts are plain UTF-8.");
        }

        return StrictUtf8.GetString(bytes);
    }
}
