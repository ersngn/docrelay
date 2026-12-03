using System.Reflection;
using System.Security.Cryptography;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.UnitTests.Persistence;

/// <summary>
/// Frozen migration SQL (BACKEND_ENGINEERING_STANDARDS.md §9, audit H7). Applied migration scripts never change: every
/// embedded script is pinned here, independently of the SHA-256 its migration passes to <see cref="MigrationScripts"/>.
/// Editing a historical script therefore fails twice: at load time (the migration's pin) and here (the reviewed
/// manifest). A new migration adds new scripts and new lines; it never edits a line.
/// </summary>
public sealed class MigrationScriptTests
{
    private static readonly Assembly Identity = typeof(DocRelay.Identity.Infrastructure.IdentityModule).Assembly;

    /// <summary>The immutable manifest: logical resource name → SHA-256 (reviewed with I01-T01, ADR-015 Amendment A4).</summary>
    private static readonly IReadOnlyDictionary<string, string> Manifest = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Identity/Migrations/20261202201055_IdentityAccounts/010_activation_guard.down.sql"] = "60e24374cf375dca33c99f2395b86ee3579891f44863a7e129c006870e98a8ff",
        ["Identity/Migrations/20261202201055_IdentityAccounts/010_activation_guard.up.sql"] = "8c41f5c61288b665b6801c566551ae2a52e07d9385afe2d2f39e27461e11e8b2",
        ["Identity/Migrations/20261202201055_IdentityAccounts/020_outbound_policies.up.sql"] = "8fa6f50e7f98a98713ab357ebcda354c944c3e7419f8952d130294f59c2e1e3a",
        ["Identity/Migrations/20261202201055_IdentityAccounts/030_schema_access.down.sql"] = "18554fb23ef743b7b5ea591252a7d24b808bebfa36648c4c80cc2b1aea9f61f2",
        ["Identity/Migrations/20261202201055_IdentityAccounts/030_schema_access.up.sql"] = "c61c6f720eb3164f1915f0546ca3b763f187c26bde5404467cf6b082c198dd54",
        ["Identity/Migrations/20261202201055_IdentityAccounts/040_grants.up.sql"] = "36685bfaa5873fb33c8e9d82f360e929bd498733539700859bcf52b576c2d2be",
    };

    [Fact]
    public void Every_embedded_migration_script_is_in_the_immutable_manifest_unchanged()
    {
        // Every DocRelay assembly shipped with the tests, loaded explicitly (independent of what earlier tests loaded).
        var embedded = Directory.EnumerateFiles(AppContext.BaseDirectory, "DocRelay.*.dll")
            .Where(static path => !Path.GetFileName(path).Contains("Tests", StringComparison.Ordinal))
            .Select(Assembly.LoadFrom)
            .SelectMany(static a => a.GetManifestResourceNames()
                .Where(static n => n.Contains("/Migrations/", StringComparison.Ordinal))
                .Select(n => (Name: n, Sha256: Sha256(a, n))))
            .ToDictionary(static r => r.Name, static r => r.Sha256, StringComparer.Ordinal);

        Assert.Equal(Manifest.OrderBy(static e => e.Key, StringComparer.Ordinal), embedded.OrderBy(static e => e.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void A_pinned_script_loads_as_strict_utf8()
    {
        var (name, sha256) = Manifest.First(static e => e.Key.EndsWith("040_grants.up.sql", StringComparison.Ordinal));
        Assert.StartsWith("-- Exact column grants", MigrationScripts.Load(Identity, name, sha256), StringComparison.Ordinal);
    }

    [Fact]
    public void Loading_fails_closed_on_a_hash_mismatch_or_a_missing_script()
    {
        var (name, sha256) = Manifest.First();
        var wrong = (sha256[0] == '0' ? "1" : "0") + sha256[1..];

        Assert.Throws<InvalidOperationException>(() => MigrationScripts.Load(Identity, name, wrong));
        Assert.Throws<InvalidOperationException>(() => MigrationScripts.Load(Identity, name.Replace(".sql", ".missing.sql", StringComparison.Ordinal), sha256));
        Assert.Throws<InvalidOperationException>(() => MigrationScripts.Load(Identity, name, sha256.ToUpperInvariant()));
    }

    private static string Sha256(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name)!;
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
