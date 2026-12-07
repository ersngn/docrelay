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

    /// <summary>
    /// The immutable manifest: logical resource name → SHA-256. The Identity account scripts were reviewed with I01-T01
    /// (ADR-015 Amendment A4); the others are the SQL the merged migrations rendered through helpers, frozen byte for byte
    /// by P1-A (the fingerprints in <c>MigrationHistoryTests</c> prove the migrations still run exactly that SQL).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> Manifest = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Identity/Migrations/20261128213516_InitialSchema/010_module_schema.down.sql"] = "22f7316c2f60e45bd7a28c5180c075f382490f619de367129c2e65be13c85a80",
        ["Identity/Migrations/20261128213516_InitialSchema/010_module_schema.up.sql"] = "478d55fb6ab5836766c6e9ac2b0c61a6925eef4ca8a6bbeac37f028b6d80febd",
        ["Identity/Migrations/20261202201055_IdentityAccounts/010_activation_guard.down.sql"] = "60e24374cf375dca33c99f2395b86ee3579891f44863a7e129c006870e98a8ff",
        ["Identity/Migrations/20261202201055_IdentityAccounts/010_activation_guard.up.sql"] = "8c41f5c61288b665b6801c566551ae2a52e07d9385afe2d2f39e27461e11e8b2",
        ["Identity/Migrations/20261202201055_IdentityAccounts/020_outbound_policies.up.sql"] = "8fa6f50e7f98a98713ab357ebcda354c944c3e7419f8952d130294f59c2e1e3a",
        ["Identity/Migrations/20261202201055_IdentityAccounts/030_schema_access.down.sql"] = "18554fb23ef743b7b5ea591252a7d24b808bebfa36648c4c80cc2b1aea9f61f2",
        ["Identity/Migrations/20261202201055_IdentityAccounts/030_schema_access.up.sql"] = "c61c6f720eb3164f1915f0546ca3b763f187c26bde5404467cf6b082c198dd54",
        ["Identity/Migrations/20261202201055_IdentityAccounts/040_grants.up.sql"] = "36685bfaa5873fb33c8e9d82f360e929bd498733539700859bcf52b576c2d2be",
        ["Messaging/Migrations/20261129190027_MessagingSchema/010_module_schema.down.sql"] = "95194968b862e8268f2b25a75b7db7aaf761ec882e92dd1ef8916b470a428f4d",
        ["Messaging/Migrations/20261129190027_MessagingSchema/010_module_schema.up.sql"] = "e313a68dd2e0bbba001acae2f73b348537f1dc8451ffdbc3bea264c1be73ed16",
        ["Messaging/Migrations/20261129190027_MessagingSchema/020_outbox_messages_row_level_security.up.sql"] = "46a7288b07b7096628ca69146bdc9875e1314982e350025a269da2d8ef365d73",
        ["Messaging/Migrations/20261129190027_MessagingSchema/021_outbox_messages_runtime_grants.up.sql"] = "ec6e99c948fac007e15fa18f87ab5d68aff49b0edd52be8b179bac4de081c744",
        ["Messaging/Migrations/20261129190027_MessagingSchema/022_outbox_messages_registry_foreign_key.up.sql"] = "b86ad473c37cfad52d0544f695a28a7b8e7a91a8e36081fdc7b0d55954cb1b41",
        ["Messaging/Migrations/20261129190027_MessagingSchema/030_inbox_messages_row_level_security.up.sql"] = "b8ecce077dd885455cbff5670c85c0766d10567d9db191d4658835514bf6cd85",
        ["Messaging/Migrations/20261129190027_MessagingSchema/031_inbox_messages_runtime_grants.up.sql"] = "c44a825b220dc45c1a79cd3388328e156cd6399744bd3675b8f7961426ca8e7d",
        ["Messaging/Migrations/20261129190027_MessagingSchema/032_inbox_messages_registry_foreign_key.up.sql"] = "244e15e2666a9bdab152541508c3ccbe93dabbcc34e8036cc9da436bcede7a66",
        ["Messaging/Migrations/20261129190027_MessagingSchema/040_jobs_row_level_security.up.sql"] = "7105f7de1bc7ea0f5e998a175ebe827abf3baef1761a92861a528c4f4f6d7831",
        ["Messaging/Migrations/20261129190027_MessagingSchema/041_jobs_runtime_grants.up.sql"] = "d95ae0c26832dafb7fb293cdd6fa816dc7013daa026d3282f65c5b8c7f8084a0",
        ["Messaging/Migrations/20261129190027_MessagingSchema/042_jobs_registry_foreign_key.up.sql"] = "dd8aaf7f55c87c17e856aabe98bf744dd790312f3555bfc87b3f9c3e8a1545d3",
        ["Messaging/Migrations/20261129190027_MessagingSchema/050_idempotency_requests_row_level_security.up.sql"] = "9e07d5ea906a7a2dbe993e3790e859293c53908cf32f5792a6a54bf92331887a",
        ["Messaging/Migrations/20261129190027_MessagingSchema/051_idempotency_requests_runtime_grants.up.sql"] = "6ec576fd708594a728d27ce50ffd7605fa8d04687f02ebb7043b22d63098cfd0",
        ["Messaging/Migrations/20261129190027_MessagingSchema/052_idempotency_requests_registry_foreign_key.up.sql"] = "89fdd580f9524773c1fc6a4e68bb3dd11091aa437bab122d1993b075912c3642",
        ["Messaging/Migrations/20261129190027_MessagingSchema/060_dispatch_queue.up.sql"] = "6d3da0afdf60540f61876bf80f4612c13256db14138b773790db64eee6401a9b",
        ["Messaging/Migrations/20261129190027_MessagingSchema/061_dispatch_queue_policies.up.sql"] = "878a9adf690d2e4a4cae1c3e45fd7dea18aa9b81701ca392d93e4d554e110412",
        ["Messaging/Migrations/20261129190027_MessagingSchema/062_dispatch_queue_grants.up.sql"] = "56b56b191788879c1eea062f801551340755bc3655a4779e102dc495c9eb01e2",
        ["Workspaces/Migrations/20261128213517_InitialSchema/010_module_schema.down.sql"] = "9198ad0b90889167c82ed3ec4940fb7fea8931cab15fe916aae9d47320ac96dc",
        ["Workspaces/Migrations/20261128213517_InitialSchema/010_module_schema.up.sql"] = "d49853eb70d954849227a12287ea9b502a1aac097ef407fd64d6b597989de62d",
        ["Workspaces/Migrations/20261129121732_WorkspaceRegistry/010_registry_row_level_security.up.sql"] = "b9056e31709c3ecec9352b94031dda4395170b6857867f232d48fc4cd0e9491d",
        ["Workspaces/Migrations/20261129121732_WorkspaceRegistry/011_registry_runtime_grants.up.sql"] = "d031fd2453ea4ff2c4475320788ca09b7755a8564a1b8e633e7dc41963043d63",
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
