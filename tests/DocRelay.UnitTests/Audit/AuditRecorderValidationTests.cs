using System.Reflection;
using System.Text.Json;
using DocRelay.Audit.Application;
using DocRelay.Audit.Contracts;
using DocRelay.Audit.Domain;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;

namespace DocRelay.UnitTests.Audit;

/// <summary>
/// U01 design §5.2 (rules 1–9) without a database: the refusal order and every rule (AL-1, AL-3, EV-2..EV-5), the null-outcome
/// rule for the 14 legacy codes (EV-1), additive v1 serialization (EV-1, R-6), test-catalog outcomes (AL-2) and catalog coverage of
/// every producer constant (CAT-1). The database-backed rows (dead deliveries, no audit row) are in the integration suite.
/// </summary>
public sealed class AuditRecorderValidationTests
{
    private static readonly Guid Workspace = Guid.CreateVersion7();
    private static readonly Guid Actor = Guid.CreateVersion7();
    private static readonly Guid Resource = Guid.CreateVersion7();
    private static readonly DateTimeOffset At = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    /// <summary>The 14 legacy (action, resource type) pairs and the emitter that produces each (design §3.2).</summary>
    public static TheoryData<string, string> Legacy => new()
    {
        { "workspace.created", "workspace" },
        { "workspace.updated", "workspace" },
        { "workspace.settings_updated", "workspace_settings" },
        { "contact.created", "contact" },
        { "contact.updated", "contact" },
        { "contact.archived", "contact" },
        { "contact.restored", "contact" },
        { "template.created", "template" },
        { "template.metadata_updated", "template" },
        { "template.archived", "template" },
        { "template.duplicated", "template" },
        { "template.draft_created", "template-version" },
        { "template.fields_replaced", "template-version" },
        { "template.published", "template-version" },
    };

    private static IntegrationEventContext Context(int schemaVersion = 1, Guid? workspace = null, Guid? correlation = null) =>
        new(Guid.CreateVersion7(), AuditRequested.Name, schemaVersion, workspace ?? Workspace,
            new IntegrationEventMetadata(Resource, 1, correlation ?? Guid.CreateVersion7()), At);

    private static AuditRequested Payload(string action = "workspace.updated", string resourceType = "workspace", string? outcome = null,
        string? reason = null, Guid? workspace = null, Guid? actor = null, Guid? resource = null, DateTimeOffset? at = null) =>
        new(action, workspace ?? Workspace, actor ?? Actor, resourceType, resource ?? Resource, at ?? At, outcome, reason);

    /// <summary>A test-host catalog (never the production one, architect m9): a non-legacy action with denied and one reason.</summary>
    private static AuditCatalog TestCatalog() => new([.. AuditCatalog.LegacyRules(),
        new AuditActionRule("probe.checked", "probe", Legacy: false, new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            [AuditOutcomes.Success] = new HashSet<string>(StringComparer.Ordinal),
            [AuditOutcomes.Denied] = new HashSet<string>(StringComparer.Ordinal) { "probe_not_permitted" },
        })]);

    private static AuditRejection Check(AuditRequested? payload, IntegrationEventContext? context = null, AuditCatalog? catalog = null) =>
        AuditRecorder.Validate(context ?? Context(), payload, catalog ?? AuditCatalog.Default, out _);

    [Theory]
    [MemberData(nameof(Legacy))]
    public void EV_1_a_legacy_code_with_a_null_outcome_is_recorded_as_success(string action, string resourceType)
    {
        Assert.Equal(AuditRejection.None, AuditRecorder.Validate(Context(), Payload(action, resourceType), AuditCatalog.Default, out var outcome));
        Assert.Equal(AuditOutcomes.Success, outcome);
    }

    /// <summary>
    /// EV-1 fixtures: each legacy code as the pre-U01 producer stored it (the a189780 contract had exactly these six properties,
    /// serialized with the outbox's Web defaults) deserializes through the registry's options to the same values with a null
    /// outcome and reason, and validates as success.
    /// </summary>
    [Theory]
    [MemberData(nameof(Legacy))]
    public void EV_1_a_stored_v1_payload_reads_back_unchanged(string action, string resourceType)
    {
        var stored = JsonSerializer.Serialize(new LegacyV1(action, Workspace, Actor, resourceType, Resource, At), IntegrationEventServiceCollectionExtensions.PayloadJson);
        Assert.Equal(["action", "workspaceId", "actorUserId", "resourceType", "resourceId", "occurredAt"],
            JsonDocument.Parse(stored).RootElement.EnumerateObject().Select(static p => p.Name));

        var read = JsonSerializer.Deserialize<AuditRequested>(stored, IntegrationEventServiceCollectionExtensions.PayloadJson)!;
        Assert.Equal(Payload(action, resourceType), read);
        Assert.Null(read.Outcome);
        Assert.Null(read.ReasonCode);
        Assert.Equal(AuditRejection.None, Check(read));
    }

    /// <summary>R-6: a legacy emission keeps exactly the six v1 names (WhenWritingNull); explicit fields round-trip.</summary>
    [Fact]
    public void EV_1_a_legacy_emission_serializes_with_the_six_v1_names_and_new_fields_round_trip()
    {
        var options = IntegrationEventServiceCollectionExtensions.PayloadJson;
        Assert.Equal(["action", "workspaceId", "actorUserId", "resourceType", "resourceId", "occurredAt"],
            JsonSerializer.SerializeToElement(Payload(), options).EnumerateObject().Select(static p => p.Name));

        var explicitOutcome = Payload("probe.checked", "probe", AuditOutcomes.Denied, "probe_not_permitted");
        var json = JsonSerializer.SerializeToElement(explicitOutcome, options);
        Assert.Equal("denied", json.GetProperty("outcome").GetString());
        Assert.Equal("probe_not_permitted", json.GetProperty("reasonCode").GetString());
        Assert.Equal(explicitOutcome, json.Deserialize<AuditRequested>(options));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void EV_5_an_unsupported_schema_version_is_refused_first(int version) =>
        Assert.Equal(AuditRejection.UnsupportedVersion, Check(Payload(workspace: Guid.CreateVersion7(), action: "nope.nope"), Context(version)));

    [Fact]
    public void Rules_2_to_7_refuse_in_order()
    {
        Assert.Equal(AuditRejection.MissingPayload, Check(null));
        Assert.Equal(AuditRejection.TenantMismatch, Check(Payload(workspace: Guid.CreateVersion7(), actor: Guid.Empty))); // TN-1, before the actor
        Assert.Equal(AuditRejection.TenantMismatch, Check(Payload(workspace: Guid.Empty)));
        Assert.Equal(AuditRejection.TenantMismatch, Check(Payload(workspace: Guid.Empty), Context(workspace: Guid.Empty)));
        Assert.Equal(AuditRejection.MissingActor, Check(Payload(actor: Guid.Empty, action: "nope.nope")));
        Assert.Equal(AuditRejection.UnknownAction, Check(Payload(action: "nope.nope", resource: Guid.Empty))); // AL-1, before the resource
        Assert.Equal(AuditRejection.UnknownAction, Check(Payload(resourceType: "contact", resource: Guid.Empty))); // AL-1 wrong resource type
        Assert.Equal(AuditRejection.UnknownAction, Check(Payload(action: "Workspace.Updated"))); // case-sensitive
        Assert.Equal(AuditRejection.MissingResource, Check(Payload(resource: Guid.Empty, at: default(DateTimeOffset))));
        Assert.Equal(AuditRejection.MissingOccurredAt, Check(Payload(at: default(DateTimeOffset))));
    }

    /// <summary>AL-3 / EV-2: a non-legacy action must state its outcome; null never means success there.</summary>
    [Fact]
    public void AL_3_EV_2_a_non_legacy_action_without_an_outcome_is_refused() =>
        Assert.Equal(AuditRejection.OutcomeRequired, Check(Payload("probe.checked", "probe"), catalog: TestCatalog()));

    /// <summary>EV-3: outcomes are exact, lowercase and allowed for the action.</summary>
    [Theory]
    [InlineData("Success")]
    [InlineData("SUCCESS")]
    [InlineData("granted")]
    [InlineData("denied")] // the legacy code allows only success
    [InlineData("failure")]
    [InlineData("")]
    public void EV_3_an_invalid_or_unlisted_outcome_is_refused(string outcome) =>
        Assert.Equal(AuditRejection.OutcomeNotAllowed, Check(Payload(outcome: outcome)));

    /// <summary>EV-4: a reason code with success, or one not listed for the action and outcome, is refused.</summary>
    [Fact]
    public void EV_4_reason_codes_are_validated()
    {
        Assert.Equal(AuditRejection.ReasonCodeNotAllowed, Check(Payload(outcome: AuditOutcomes.Success, reason: "anything")));
        Assert.Equal(AuditRejection.ReasonCodeNotAllowed, Check(Payload(reason: "anything"))); // legacy null outcome is success
        Assert.Equal(AuditRejection.ReasonCodeNotAllowed, Check(Payload("probe.checked", "probe", AuditOutcomes.Denied, "unlisted_reason"), catalog: TestCatalog()));
        Assert.Equal(AuditRejection.ReasonCodeNotAllowed, Check(Payload("probe.checked", "probe", AuditOutcomes.Success, "probe_not_permitted"), catalog: TestCatalog()));
    }

    /// <summary>AL-2: a test catalog entry records an explicit denied outcome with its listed reason.</summary>
    [Fact]
    public void AL_2_an_explicit_denied_outcome_with_its_listed_reason_is_accepted()
    {
        Assert.Equal(AuditRejection.None,
            AuditRecorder.Validate(Context(), Payload("probe.checked", "probe", AuditOutcomes.Denied, "probe_not_permitted"), TestCatalog(), out var outcome));
        Assert.Equal(AuditOutcomes.Denied, outcome);
        Assert.Equal(AuditRejection.None, Check(Payload("probe.checked", "probe", AuditOutcomes.Success), catalog: TestCatalog()));
    }

    /// <summary>The production catalog is exactly the 14 legacy codes, success only, no reason codes (no producer adds others yet).</summary>
    [Fact]
    public void The_production_catalog_is_exactly_the_legacy_codes()
    {
        var expected = Legacy.Select(static row => row.Data).Order().ToList();
        Assert.Equal(expected, AuditCatalog.LegacyRules().Select(static r => (r.Action, r.ResourceType)).Order().ToList());
        Assert.All(AuditCatalog.LegacyRules(), static r =>
        {
            Assert.True(r.Legacy);
            Assert.Equal([AuditOutcomes.Success], r.Outcomes.Keys);
            Assert.Empty(r.Outcomes[AuditOutcomes.Success]);
        });
    }

    /// <summary>
    /// CAT-1: every action constant of a producer (a <c>const string …Action</c> holding an action code, in any DocRelay assembly)
    /// is in the catalog, and the catalog has no code that no producer declares. The portal label half is U01-T02.
    /// </summary>
    [Fact]
    public void CAT_1_the_catalog_covers_every_producer_action_constant()
    {
        var declared = Directory.GetFiles(AppContext.BaseDirectory, "DocRelay.*.dll")
            .Where(static f => !Path.GetFileName(f).StartsWith("DocRelay.UnitTests", StringComparison.Ordinal))
            .Select(static f => Assembly.Load(AssemblyName.GetAssemblyName(f)))
            .SelectMany(static a => a.GetTypes())
            .SelectMany(static t => t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            .Where(static f => f.IsLiteral && f.FieldType == typeof(string) && f.Name.EndsWith("Action", StringComparison.Ordinal))
            .Select(static f => (string)f.GetRawConstantValue()!)
            .Where(static v => System.Text.RegularExpressions.Regex.IsMatch(v, @"^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$"))
            .ToHashSet(StringComparer.Ordinal);

        // The scan reaches every producer: W01 (Audit.Contracts), W02, C01 and T02/T03.
        Assert.Contains(AuditRequested.WorkspaceCreatedAction, declared);
        Assert.Contains(DocRelay.Workspaces.Application.Workspaces.UpdateWorkspaceSettingsHandler.UpdatedAction, declared);
        Assert.Contains(DocRelay.Contacts.Application.Contacts.ContactWriter.RestoredAction, declared);
        Assert.Contains(DocRelay.Templates.Application.Templates.TemplateWriter.PublishedAction, declared);
        Assert.Equal(14, declared.Count);
        Assert.Equal(declared.Order(StringComparer.Ordinal), AuditCatalog.LegacyRules().Select(static r => r.Action).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// CAT-1 portal half (U01-T02, design §5.8, architect m7): the BUS-14 page's catalog (<c>apps/portal/lib/activity/catalog.ts</c>,
    /// whose TR and EN labels the portal's type check and tests require for every code it lists) holds exactly the production
    /// catalog's (action, resource type) pairs. A code added here without a portal label fails this backend test; the portal's
    /// own test reads this catalog the other way round.
    /// </summary>
    [Fact]
    public void CAT_1_the_portal_activity_catalog_equals_the_production_catalog()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocRelay.slnx")))
        {
            dir = dir.Parent;
        }

        var source = File.ReadAllText(Path.Combine(dir!.FullName, "apps", "portal", "lib", "activity", "catalog.ts"));
        var block = System.Text.RegularExpressions.Regex.Match(source, @"export const AUDIT_ACTIONS = \{(?<body>[^}]*)\}").Groups["body"].Value;
        var portal = System.Text.RegularExpressions.Regex.Matches(block, @"""(?<action>[a-z][a-z0-9_.]*)"": ""(?<resource>[a-z][a-z0-9_-]*)""")
            .Select(static m => $"{m.Groups["action"].Value}|{m.Groups["resource"].Value}")
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(14, portal.Count); // the parser found the list
        Assert.Equal(AuditCatalog.Default.Rules.Select(static r => $"{r.Action}|{r.ResourceType}").Order(StringComparer.Ordinal), portal);
    }

    /// <summary>The v1 contract as it stood at <c>a189780</c> (six properties), for the EV-1 fixtures.</summary>
    private sealed record LegacyV1(string Action, Guid WorkspaceId, Guid ActorUserId, string ResourceType, Guid ResourceId, DateTimeOffset OccurredAt);
}
