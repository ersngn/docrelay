using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// Merged migrations are immutable history (P1-A, audit H7). Every migration's operations are pinned by a fingerprint
/// taken from the merged main before its SQL was frozen into scripts: the SQL text of every statement, byte for byte and
/// in order, and every value of every other operation (provider annotations excepted). A migration that would run
/// anything else than it ran when it was merged fails here, without a database.
/// <para>The messaging migration's line was pinned again once, before this test was merged, when the description
/// began to include values of every simple type (a <c>smallint</c> default was left out before). The new value is the
/// same on the commit before the SQL was frozen and after it (P1-FINAL evidence).</para>
/// </summary>
public sealed class MigrationHistoryTests
{
    /// <summary>Migration type → SHA-256 of its up and down operations. A new migration adds a line; no line ever changes.</summary>
    private static readonly IReadOnlyDictionary<string, string> Fingerprints = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["DocRelay.Access.Infrastructure.Persistence.Migrations.InitialSchema"] = "3b8f6d496facf38b717d32c12b643b44304c0a0b048c7b7dbf857b237b0f96ec",
        ["DocRelay.Audit.Infrastructure.Persistence.Migrations.InitialSchema"] = "d1baa539594c53724a8d86d055264f5e955c8d1a6eeee9b234f4be272d56252d",
        ["DocRelay.Automation.Infrastructure.Persistence.Migrations.InitialSchema"] = "c5b562263580646393348ea0bf30117270cb4b1f276bddde670ad92f0c506249",
        ["DocRelay.Billing.Infrastructure.Persistence.Migrations.InitialSchema"] = "98334eaa782f217fc8cbd6876421cc0896965c9096da3d4ede85ea4cfc34f1ec",
        ["DocRelay.BuildingBlocks.Infrastructure.Messaging.Migrations.MessagingSchema"] = "d7d05182081c9601e500104821581b8b5df3a2843ecbba02778129bf0fc56e68",
        ["DocRelay.Collections.Infrastructure.Persistence.Migrations.InitialSchema"] = "55db8a401df673ae84e480f808f33528f9e9a3091cb29afa16826cd11d8b8c77",
        ["DocRelay.Contacts.Infrastructure.Persistence.Migrations.InitialSchema"] = "6e3df8ecd60b2a04d7e34a4cd071f9a1af85836f7fc0986dbc9d36046ee3a2d5",
        ["DocRelay.Documents.Infrastructure.Persistence.Migrations.InitialSchema"] = "88e9083c5d7f50e2733c792a56996b67bac08fe077b42301f3e10c6a4c9b6f53",
        ["DocRelay.Exports.Infrastructure.Persistence.Migrations.InitialSchema"] = "e181d132c257b452b576243632d42ec47b18feb675c897c52d1080cb55d5c4d9",
        ["DocRelay.Identity.Infrastructure.Persistence.Migrations.BusinessSessions"] = "42b551738077c65944845033146a88100cc79df2e8e4e2f9233fc68a4be456c6",
        ["DocRelay.Identity.Infrastructure.Persistence.Migrations.IdentityMfa"] = "563c80a8fe51e2e4730db80db889556536f9e143e2c49e8aa82735e5ce5eea57",
        ["DocRelay.Audit.Infrastructure.Persistence.Migrations.AuditEvents"] = "40f7a5146a9457154e2d92a094ff2995da99e9cc4d0e581b79c73a875c54e7f9",
        ["DocRelay.BuildingBlocks.Infrastructure.Messaging.Migrations.MessagingCatchUpAccess"] = "909eaca160b791934aff23c60cac8232d2534420e04b631d01f18fcc24b0614a",
        ["DocRelay.Identity.Infrastructure.Persistence.Migrations.ConsentRecords"] = "99225f2598820cea2c8163d4e3eb83def9fcac5ee7430d78e786056924d4d47f",
        ["DocRelay.Identity.Infrastructure.Persistence.Migrations.IdentityAccounts"] = "2026bb6cfee5bed9c970e54956d192b4f5a595d0a489610b0b0544bc2d3fc5a8",
        ["DocRelay.Identity.Infrastructure.Persistence.Migrations.RequestQuotas"] = "56b0b9c5ef2e6587ef1d07b9fd1d6ec1c7d048de6b0d2bc2d3d8530902683fe0",
        ["DocRelay.Identity.Infrastructure.Persistence.Migrations.OutboundMailerTerminalSelect"] = "912c6bc61591e58496593ee4821cee33adb976e93ab9ec10c90a970d56edd8f3",
        ["DocRelay.Identity.Infrastructure.Persistence.Migrations.InitialSchema"] = "c6f04b8260fe03274ecc2ab47c9b776e5cffbdc83f6e70c87e50624af7b31d19",
        ["DocRelay.Reporting.Infrastructure.Persistence.Migrations.InitialSchema"] = "6b18a8c0f7e5c2783df729a045549475abdf136e27cf3a386c1ccaf53b22c94b",
        ["DocRelay.Templates.Infrastructure.Persistence.Migrations.InitialSchema"] = "f9aed0d6780ccc2eb3a7a16583c2e8933767403098e53a5ac0f66666b6cdff4d",
        ["DocRelay.Workspaces.Infrastructure.Persistence.Migrations.InitialSchema"] = "1feda4aedd49ae7d7d9f75a3b54b3d37b0007a7383a583907b13b2647926dab9",
        ["DocRelay.Workspaces.Infrastructure.Persistence.Migrations.WorkspaceOnboarding"] = "a27a6d7f8f7851211c0a2c450100fbe1598cd6b17fc59cfa70c691681531537c",
        // C01-T01 (design §5.2): contacts.contacts, its indexes, and the frozen RLS, grant and registry-FK scripts.
        ["DocRelay.Contacts.Infrastructure.Persistence.Migrations.ContactDirectory"] = "9e7827fc0f5046cf5b43a69e0c1830e54ef9d9115beeeb0ead7a0569d4df7b50",
        // T02-T01 (design §6.1–§6.4): the three templates tables, their keys and indexes, and the frozen RLS, restrictive
        // policy, grant and foreign-key scripts.
        ["DocRelay.Templates.Infrastructure.Persistence.Migrations.TemplateLibrary"] = "19dc5644717940d5d4c127d2daa1880da71f8ed3aed945838c73d9024fe6ae63",
        // T03-T01 (design T03 §5): the version name snapshot, the state CHECKs, and the frozen publish-aware policy, grant and
        // guard-trigger scripts (up and down).
        ["DocRelay.Templates.Infrastructure.Persistence.Migrations.TemplatePublishing"] = "343d416a7c8ade6c9c464cc115cec3a98506073a5b552306edfb7490987468b5",
        // W02-T01 (design W02 §5.1, ADR-023): the default reminder policy column and CHECK, and the frozen column-UPDATE grants.
        ["DocRelay.Workspaces.Infrastructure.Persistence.Migrations.WorkspaceSettings"] = "b16596000cd221403939f58023274a87937c28187589fcd4932467d5bce92718",
        ["DocRelay.Workspaces.Infrastructure.Persistence.Migrations.WorkspaceRegistry"] = "7535ad09fae070a2710bde3e8d85d027a4bdbb9da7fad12691b7333babf6376c",
        // B01-T01 (design §5.2): the global catalogue with its inactive seed, the five billing tenant tables, and the frozen RLS,
        // grant and foreign-key scripts.
        ["DocRelay.Billing.Infrastructure.Persistence.Migrations.BillingTrialsAndUsage"] = "ad22bf9ddc51400014796de55f34759942abe746dc2567a8946e1abe849979ef",
        // N01 (design §4.6, ADR-016 Amendment A2): the dispatch queue lane, its CHECK, index and column grants (frozen scripts, up and down).
        ["DocRelay.BuildingBlocks.Infrastructure.Messaging.Migrations.MessagingJobLanes"] = "8d01b3e70d4dafdca7348d5a4d911fb22f296ed7824e8f4aec5fea7042388b2b",
        // N01 (design §4.3): the notifications and their delivery attempts, with the frozen RLS, grant and foreign-key scripts.
        ["DocRelay.Automation.Infrastructure.Persistence.Migrations.Notifications"] = "4cf886247fc3e74de50f2be39ee9496de20d89120a31a071b3d6fc44ae83a00a",
    };

    private static readonly List<Type> Migrations = IlCalls.DocRelayAssemblies().SelectMany(static a => a.GetTypes())
        .Where(static t => !t.IsAbstract && typeof(Migration).IsAssignableFrom(t))
        .OrderBy(static t => t.FullName, StringComparer.Ordinal).ToList();

    [Fact]
    public void Every_merged_migration_runs_exactly_the_operations_it_ran_when_it_was_merged()
    {
        var actual = Migrations.ToDictionary(static t => t.FullName!, static t => Fingerprint((Migration)Activator.CreateInstance(t)!), StringComparer.Ordinal);

        Assert.True(
            Fingerprints.OrderBy(static e => e.Key, StringComparer.Ordinal).SequenceEqual(actual.OrderBy(static e => e.Key, StringComparer.Ordinal)),
            "migration fingerprints differ:\n" + string.Join("\n", actual.OrderBy(static e => e.Key, StringComparer.Ordinal).Select(static e => $"        [\"{e.Key}\"] = \"{e.Value}\",")));
    }

    /// <summary>
    /// The upgrade path: a database migrated by an earlier build records each migration under its id, so a migration
    /// that keeps its id is never run again there. Freezing the SQL must not change an id.
    /// </summary>
    [Fact]
    public void Every_merged_migration_keeps_its_id()
    {
        var ids = Migrations.Select(static t => t.GetCustomAttribute<MigrationAttribute>()!.Id).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(
        [
            "20261128213516_InitialSchema", "20261128213517_InitialSchema", "20261128213518_InitialSchema", "20261128213520_InitialSchema",
            "20261128213521_InitialSchema", "20261128213522_InitialSchema", "20261128213523_InitialSchema", "20261128213524_InitialSchema",
            "20261128213525_InitialSchema", "20261128213527_InitialSchema", "20261128213528_InitialSchema", "20261128213529_InitialSchema",
            "20261129121732_WorkspaceRegistry", "20261129190027_MessagingSchema", "20261202201055_IdentityAccounts",
            "20261207121538_ConsentRecords", "20261208072055_RequestQuotas", "20261208102951_OutboundMailerTerminalSelect",
            "20261208133838_BusinessSessions",
            "20261209170844_WorkspaceOnboarding",
            "20261210120103_ContactDirectory",
            "20261214084337_TemplateLibrary", "20261218185644_TemplatePublishing",
            "20261219100813_WorkspaceSettings",
            "20261220074059_BillingTrialsAndUsage",
            "20261220190642_IdentityMfa", "20261221134312_AuditEvents", "20261221134432_MessagingCatchUpAccess",
            "20261223101643_MessagingJobLanes",
            "20261223133452_Notifications",
        ], ids);
    }

    private static string Fingerprint(Migration migration)
    {
        var text = new StringBuilder();
        foreach (var (direction, operations) in new[] { ("up", migration.UpOperations), ("down", migration.DownOperations) })
        {
            foreach (var operation in operations)
            {
                text.Append(direction).Append('|');
                Describe(operation, text, depth: 0);
                text.Append('\n');
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>
    /// The type and every value of an operation, nested operations and lists included, in a stable order. Provider
    /// annotations are reached through an indexer and methods, not through properties, and are not part of it.
    /// </summary>
    private static void Describe(object value, StringBuilder text, int depth)
    {
        Assert.True(depth < 6, "unexpected nesting in a migration operation");
        text.Append(value.GetType().Name).Append('{');
        foreach (var property in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(static p => p.GetIndexParameters().Length == 0).OrderBy(static p => p.Name, StringComparer.Ordinal))
        {
            var current = property.GetValue(value);
            switch (current)
            {
                case null:
                    break;
                case string or bool or int or long or decimal or Enum or Type:
                    text.Append(property.Name).Append('=').Append(Simple(current, value, property)).Append(';');
                    break;
                case MigrationOperation nested:
                    text.Append(property.Name).Append('=');
                    Describe(nested, text, depth + 1);
                    text.Append(';');
                    break;
                case IEnumerable items and not IDictionary:
                    text.Append(property.Name).Append("=[");
                    foreach (var item in items)
                    {
                        if (item is MigrationOperation operation)
                        {
                            Describe(operation, text, depth + 1);
                        }
                        else
                        {
                            text.Append(item is null ? "" : Simple(item, value, property));
                        }

                        text.Append(',');
                    }

                    text.Append("];");
                    break;
                default:
                    text.Append(property.Name).Append('=').Append(Simple(current, value, property)).Append(';');
                    break;
            }
        }

        text.Append('}');
    }

    /// <summary>
    /// A simple value as text. A value of a type this description does not know would be left out of the fingerprint
    /// without a trace, so it fails instead: describe the type here before pinning a migration that carries it.
    /// </summary>
    private static string Simple(object current, object owner, PropertyInfo property)
    {
        switch (current)
        {
            case string or bool or int or long or decimal or Enum or Type or short or byte or sbyte or ushort or uint or ulong or float or double or char or Guid:
                return Convert.ToString(current, System.Globalization.CultureInfo.InvariantCulture)!;
            case DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan:
                return ((IFormattable)current).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            default:
                Assert.Fail($"{owner.GetType().Name}.{property.Name} carries a {current.GetType().FullName}, which the fingerprint does not describe.");
                return "";
        }
    }
}
