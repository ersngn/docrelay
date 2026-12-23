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
        ["Access/Migrations/20261128213522_InitialSchema/010_module_schema.down.sql"] = "f5e4d1d1de05a99f4bfde852318e9b2ab76d795ac48fe0edf2302ec97aea0c2e",
        ["Access/Migrations/20261128213522_InitialSchema/010_module_schema.up.sql"] = "644013bdeb8ea23164b443f4981f51f52a03786987cb0c91626b75874329aa59",
        ["Audit/Migrations/20261128213528_InitialSchema/010_module_schema.down.sql"] = "b0dab959c7c510636729d9ece3599656a7fb0a60b7bc7b24426d39be8ad93e1e",
        ["Audit/Migrations/20261128213528_InitialSchema/010_module_schema.up.sql"] = "4ccd9e36d93b19197c4fcd646e7a57c90536757f46ba7fcc3fc53357f49b58ac",
        ["Automation/Migrations/20261128213524_InitialSchema/010_module_schema.down.sql"] = "f2d891b6db44c4bf75f538f281f7da0f1d3c1576e8002ac77a47e800517d4869",
        ["Automation/Migrations/20261128213524_InitialSchema/010_module_schema.up.sql"] = "29e0713ab558f20c089f6ee323ffbe7c27fb716b0ca3daa2a89a8772dc8c4bd3",
        ["Billing/Migrations/20261128213525_InitialSchema/010_module_schema.down.sql"] = "24d7c02d92f1ebb988583e38de012a9decab4fe37dc4b074b312ef5925691ae9",
        ["Billing/Migrations/20261128213525_InitialSchema/010_module_schema.up.sql"] = "da9dbc867442564a3dbc1f6d50ebd5b0944c34ca2f250123d7691fdc31959889",
        // B01-T01 (design §5.2): RLS on the five billing tenant tables, the runtime grants, and the tenant foreign keys.
        ["Billing/Migrations/20261220074059_BillingTrialsAndUsage/010_row_level_security.up.sql"] = "9e2df605423cbd609f7feb59d84671954526dc09072b586b99266b3928743ffb",
        ["Billing/Migrations/20261220074059_BillingTrialsAndUsage/011_grants.up.sql"] = "2d3fdf0dee0b0081fb2bb6aa46c1e34e05f4c9a6399bbe8e3c9efde47c6b69a4",
        ["Billing/Migrations/20261220074059_BillingTrialsAndUsage/012_foreign_keys.up.sql"] = "68b3c97865bc06ca9c074969ea9bb058fca9bed065438e75a159e09d8a642c0f",
        ["Collections/Migrations/20261128213521_InitialSchema/010_module_schema.down.sql"] = "3e9afca41395432f645924ca497d9bb0b08cfad6d8af71608015c4ddf4045ce6",
        ["Collections/Migrations/20261128213521_InitialSchema/010_module_schema.up.sql"] = "9da10ae2bf0be1005fb23eb4bbc3fc368ae3342335d7557a8de9457b1305bd15",
        ["Contacts/Migrations/20261128213518_InitialSchema/010_module_schema.down.sql"] = "4d458323a3a1c6bb807a4265d3607be20faeb69d3c7913fd07308d1bb2acfc09",
        ["Contacts/Migrations/20261128213518_InitialSchema/010_module_schema.up.sql"] = "ace2422cc06f113a9b1685ddd0ea2a5cffb6bdf9cd2c8a61c053ecb031864909",
        ["Documents/Migrations/20261128213523_InitialSchema/010_module_schema.down.sql"] = "b108848388e45d67a087476f35a32c480d17ad0443004b0baa673447496d36a0",
        ["Documents/Migrations/20261128213523_InitialSchema/010_module_schema.up.sql"] = "580b55df2ec552b25de2b8d176868a748d53a64d342a4d1147a6690411eb4359",
        ["Exports/Migrations/20261128213527_InitialSchema/010_module_schema.down.sql"] = "300fc49748a53e21cc9a5d43de00bd37177a2429921d3378db813551b0fc405d",
        ["Exports/Migrations/20261128213527_InitialSchema/010_module_schema.up.sql"] = "bc6b383b665cf28653f992c86034450d2bfb0e597327c7457d5816b6de247918",
        ["Identity/Migrations/20261128213516_InitialSchema/010_module_schema.down.sql"] = "22f7316c2f60e45bd7a28c5180c075f382490f619de367129c2e65be13c85a80",
        ["Identity/Migrations/20261128213516_InitialSchema/010_module_schema.up.sql"] = "478d55fb6ab5836766c6e9ac2b0c61a6925eef4ca8a6bbeac37f028b6d80febd",
        ["Identity/Migrations/20261202201055_IdentityAccounts/010_activation_guard.down.sql"] = "60e24374cf375dca33c99f2395b86ee3579891f44863a7e129c006870e98a8ff",
        ["Identity/Migrations/20261202201055_IdentityAccounts/010_activation_guard.up.sql"] = "8c41f5c61288b665b6801c566551ae2a52e07d9385afe2d2f39e27461e11e8b2",
        ["Identity/Migrations/20261202201055_IdentityAccounts/020_outbound_policies.up.sql"] = "8fa6f50e7f98a98713ab357ebcda354c944c3e7419f8952d130294f59c2e1e3a",
        ["Identity/Migrations/20261202201055_IdentityAccounts/030_schema_access.down.sql"] = "18554fb23ef743b7b5ea591252a7d24b808bebfa36648c4c80cc2b1aea9f61f2",
        ["Identity/Migrations/20261202201055_IdentityAccounts/030_schema_access.up.sql"] = "c61c6f720eb3164f1915f0546ca3b763f187c26bde5404467cf6b082c198dd54",
        ["Identity/Migrations/20261202201055_IdentityAccounts/040_grants.up.sql"] = "36685bfaa5873fb33c8e9d82f360e929bd498733539700859bcf52b576c2d2be",
        ["Identity/Migrations/20261207121538_ConsentRecords/010_grants.up.sql"] = "2eb5dbdfc3909b4bb7b250d6f877bd77fa6c44830195d54b4a615c534a1fc3b5",
        ["Identity/Migrations/20261208072055_RequestQuotas/010_grants.up.sql"] = "35bbf9b9a8ab86d785a7cf64c3126a5def84a82a548463da29e768ca634348fd",
        ["Identity/Migrations/20261208133838_BusinessSessions/010_grants.down.sql"] = "d3387d943aaf0b2fdcb86979eb8b9e2e8fa4cda8c96ff191dd103e1e56b2e19f",
        ["Identity/Migrations/20261208133838_BusinessSessions/010_grants.up.sql"] = "21a031fdadd9641719eb90b33a7c4ee7e96010f85efb26927b5deb46e737e5e1",
        ["Identity/Migrations/20261220190642_IdentityMfa/010_grants.down.sql"] = "73156666159a7004022fee6b86b06a1178871b2e2b4d0e83d112729ad5018bb3",
        ["Identity/Migrations/20261220190642_IdentityMfa/010_grants.up.sql"] = "617f8033c439515ba649d0e2aec96124e4d9ad0ecdbd1caf31ae4c2cfad3d433",
        ["Identity/Migrations/20261220190642_IdentityMfa/020_guards.down.sql"] = "54fb2d889aa1a40fce1b405fa2922d799b837eba8b7b061352d99aa742ee856e",
        ["Identity/Migrations/20261220190642_IdentityMfa/020_guards.up.sql"] = "410838d5dcbfc292b54ad36d2e23c751ab2eb102f11193c25fb6efb5a8f3876a",
        ["Identity/Migrations/20261208102951_OutboundMailerTerminalSelect/010_mailer_terminal_select.down.sql"] = "eea49ae46ddcff9ad7550129b015ff7d12ac57286bd72bce7f77218f56c023a2",
        ["Identity/Migrations/20261208102951_OutboundMailerTerminalSelect/010_mailer_terminal_select.up.sql"] = "94dfd4723b21dfed4db8850dd0ddc0fd35ab36799455abdf40429b039cd6ad00",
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
        ["Reporting/Migrations/20261128213529_InitialSchema/010_module_schema.down.sql"] = "a04b73d7ed04548d842dba09597ac3619a3600bf29110ee44cc8bd57303f9ada",
        ["Reporting/Migrations/20261128213529_InitialSchema/010_module_schema.up.sql"] = "779ccefb537775bd92b3529615b9177dfabb4123e8d97b30f9525acff4e4ac02",
        ["Templates/Migrations/20261128213520_InitialSchema/010_module_schema.down.sql"] = "8f8f22d4fcccb07492d922524a1a6284533221299b6a2ebcf075c6fbf6dc650f",
        ["Templates/Migrations/20261128213520_InitialSchema/010_module_schema.up.sql"] = "bb21828af60a757e224fc57af53f0e2e4b257f055b07033bc3154bb8c217f9a0",
        // T02-T01 (design §6.1–§6.4): tenant_scope and the five restrictive policies, the least-privilege grants, and the
        // registry, composite and three-column pointer foreign keys.
        ["Templates/Migrations/20261214084337_TemplateLibrary/010_row_level_security.up.sql"] = "aa06cdd2dabcc2502a022984e02d5ea0609ee469f09c5e0ee3ceeb83ff5e9064",
        ["Templates/Migrations/20261214084337_TemplateLibrary/011_grants.up.sql"] = "bcafbf5280fc49e45d6490ba5ef90ee9f97df9a9a640633e569a61b08e20309e",
        ["Templates/Migrations/20261214084337_TemplateLibrary/012_foreign_keys.up.sql"] = "7fa2e0c50568110aaa95641f41257d4e655e29b31c59ba85671ed59362bd905a",
        // T03-T01 (design T03 §5.2-§5.4): publish-aware policies, grants and the two guard triggers; Down for development only.
        ["Templates/Migrations/20261218185644_TemplatePublishing/010_publishing_security.down.sql"] = "4bee6f6e01e1dd315b8808b0e8d86add6c94d27e8ecdc6146dd947e2c00b9468",
        ["Templates/Migrations/20261218185644_TemplatePublishing/010_publishing_security.up.sql"] = "891d3f4a49ffc3464ad9948e77a571398c247fe121fd57a07a9b7689c24a8ccd",
        ["Workspaces/Migrations/20261128213517_InitialSchema/010_module_schema.down.sql"] = "9198ad0b90889167c82ed3ec4940fb7fea8931cab15fe916aae9d47320ac96dc",
        ["Workspaces/Migrations/20261128213517_InitialSchema/010_module_schema.up.sql"] = "d49853eb70d954849227a12287ea9b502a1aac097ef407fd64d6b597989de62d",
        ["Workspaces/Migrations/20261129121732_WorkspaceRegistry/010_registry_row_level_security.up.sql"] = "b9056e31709c3ecec9352b94031dda4395170b6857867f232d48fc4cd0e9491d",
        ["Workspaces/Migrations/20261129121732_WorkspaceRegistry/011_registry_runtime_grants.up.sql"] = "d031fd2453ea4ff2c4475320788ca09b7755a8564a1b8e633e7dc41963043d63",
        ["Workspaces/Migrations/20261209170844_WorkspaceOnboarding/010_row_level_security.up.sql"] = "f2a04b26c6d27ca91dbdc5e0d6d3f754b1295e0dfdd37d7a71c437bf5dde48e2",
        ["Workspaces/Migrations/20261209170844_WorkspaceOnboarding/011_grants.up.sql"] = "923ef7b35e5aeb9074fb53e11c1663731cd473c5fc352f490ba7cffee6323a5e",
        ["Workspaces/Migrations/20261209170844_WorkspaceOnboarding/012_foreign_keys.up.sql"] = "88ba2a0c33a36e2683f24acdf1a5cc2843dbb4db6552c460feb1e3bc1abede03",
        ["Workspaces/Migrations/20261209170844_WorkspaceOnboarding/090_restore_w00_state.down.sql"] = "41bdcc17857753ca7405eb0eaf65ebc36b5dcc7e6c2524ece197bf11c1d15f71",
        ["Workspaces/Migrations/20261219100813_WorkspaceSettings/010_settings_grants.down.sql"] = "faa9dbe58ec19bcbfab870c85ef50388de85963a2b43616c3faf5bab535682de",
        ["Workspaces/Migrations/20261219100813_WorkspaceSettings/010_settings_grants.up.sql"] = "34bc78e55ba96a21eab85a1c5cd132341f219929664c5a09cc30e76f7f6c5bef",
        // C01-T01 (design §5.2): RLS, grants and the registry foreign key of contacts.contacts.
        ["Contacts/Migrations/20261210120103_ContactDirectory/010_row_level_security.up.sql"] = "413438dd768b3c9f296d100098db9c2b67ab5ad443ee4d9817959218c88248df",
        ["Contacts/Migrations/20261210120103_ContactDirectory/011_grants.up.sql"] = "a1ba844742b6cf47f2337e1afa48f0cece414cf199bc1a8ccf3193ae764d8481",
        ["Contacts/Migrations/20261210120103_ContactDirectory/012_foreign_keys.up.sql"] = "a7f75a3156073c115f3dc00e7dbb1842464c0a73421aefadb865e29b2abba55d",
        // U01-T01 (design §5.1, §5.4 steps 2–3): audit_events RLS, append-only grants and guards, and its registry foreign key;
        // the messaging tenant_scope reclassification and the narrowed scheduler catch-up read (ADR-016 Amendment A1).
        ["Audit/Migrations/20261221134312_AuditEvents/010_row_level_security.up.sql"] = "1780f8857d32dc4284a8ad04986b5cdd4c2b1662be4ff2e6d9a82fa5e33af08f",
        ["Audit/Migrations/20261221134312_AuditEvents/011_grants.up.sql"] = "6e9bb3387450f0795c5498e0d0f38289129484558ac489a2568b7638ad33ab5d",
        ["Audit/Migrations/20261221134312_AuditEvents/012_append_only_guard.up.sql"] = "5bcfc24cabdcd25c6cd3255860f50117986f7af1b950e81861d7622c8bb92a8e",
        ["Audit/Migrations/20261221134312_AuditEvents/013_foreign_keys.up.sql"] = "f3f7df47d81201eccea856658a74ba1085938ce9f76c19a2a5f6b74a26079f77",
        ["Audit/Migrations/20261221134312_AuditEvents/090_drop_append_only_guard.down.sql"] = "f3139aa4084c4a4738a80253b178a61d86f5576b8b82ceb1a5d14a8ecc221c0e",
        ["Messaging/Migrations/20261221134432_MessagingCatchUpAccess/010_tenant_scope_named_role.up.sql"] = "73e668d4bc4a2f76a901ba6ac8e1f28998e6710928732b59bb40cd922445845e",
        ["Messaging/Migrations/20261221134432_MessagingCatchUpAccess/011_scheduler_catch_up_read.up.sql"] = "e6262ad62c87278f09c41295df27d56b206b9ba326a138ca9f605461c9513a2d",
        ["Messaging/Migrations/20261221134432_MessagingCatchUpAccess/090_restore.down.sql"] = "6c03e24fa66bc8cef6e87356786ca898283dbbfd29cc6ec76a9767f6e62334f9",
        ["Messaging/Migrations/20261223101643_MessagingJobLanes/010_dispatch_queue_lane.up.sql"] = "0e081ed879ad79be87d7a743a75cebde33f123a77328a00fd45a01d5be2fc341",
        ["Messaging/Migrations/20261223101643_MessagingJobLanes/090_restore.down.sql"] = "de839958f9c02dab6468e25c7b5a12b10d1590068b6143637cdd4905be2f899f",
        // N01 (design §4.3): RLS, column grants, registry and composite foreign keys of the notifications and their delivery attempts.
        ["Automation/Migrations/20261223133452_Notifications/010_row_level_security.up.sql"] = "e6805dc889c30b39c7faa93aac92b1f1f7faa998ac4fe105e9b339807f2de8a3",
        ["Automation/Migrations/20261223133452_Notifications/011_grants.up.sql"] = "e513f239c001136bf40e4cc91a59163636bbca7d83269bc87acd5eac240c6e06",
        ["Automation/Migrations/20261223133452_Notifications/012_foreign_keys.up.sql"] = "4bc3cb987ab29d92a0732e3759061793b7b0ad1de29b02d5854637d0726c5160",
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
