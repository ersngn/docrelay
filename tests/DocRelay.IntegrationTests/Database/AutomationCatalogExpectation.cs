namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// The reviewed catalog contract of the <c>automation</c> schema (N01 design §4.3), owned by the tests and independent of the code under test (P1-B): captured once
/// from PostgreSQL 17.8 after migrating the N01 branch and reviewed against the design. The canonical <c>tenant_scope</c> policy on both tables; SELECT, a column INSERT
/// without the times the database sets and an UPDATE of the delivery state only, for the runtime role alone (no DELETE, TRUNCATE, REFERENCES or TRIGGER); the CHECKs
/// that keep a payload out of every final state and server text out of every code; the partial unique index that refuses a second possible acceptance; every foreign key
/// RESTRICT. No trigger and no function.
/// </summary>
internal static class AutomationCatalogExpectation
{
    public const string Schema = "automation";

    private const string Statuses = "CHECK (((status)::text = ANY ((ARRAY['queued'::character varying, 'sending'::character varying, 'sent'::character varying, 'delivered'::character varying, 'bounced'::character varying, 'failed'::character varying, 'suppressed'::character varying, 'cancelled'::character varying])::text[])))";

    private const string TenantScope = "tenant_scope|true|*|public|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)";

    /// <summary>Every column: <c>table|position|name|type|not null|default</c>; both <c>created_at</c> default to the database clock.</summary>
    public static IReadOnlySet<string> Columns { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "notifications|1|id|uuid|t|",
        "notifications|2|workspace_id|uuid|t|",
        "notifications|3|collection_id|uuid|f|",
        "notifications|4|kind|character varying(48)|t|",
        "notifications|5|delivery_address|character varying(256)|t|",
        "notifications|6|locale|character varying(10)|t|",
        "notifications|7|status|character varying(48)|t|",
        "notifications|8|dedup_key|character varying(180)|t|",
        "notifications|9|protected_payload|bytea|f|",
        "notifications|10|payload_expires_at|timestamp with time zone|f|",
        "notifications|11|last_error_code|character varying(80)|f|",
        "notifications|12|sent_at|timestamp with time zone|f|",
        "notifications|13|created_at|timestamp with time zone|t|clock_timestamp()",
        "delivery_attempts|1|id|uuid|t|",
        "delivery_attempts|2|workspace_id|uuid|t|",
        "delivery_attempts|3|notification_id|uuid|t|",
        "delivery_attempts|4|attempt_no|integer|t|",
        "delivery_attempts|5|provider|character varying(40)|t|",
        "delivery_attempts|6|provider_message_id|character varying(180)|f|",
        "delivery_attempts|7|status|character varying(48)|t|",
        "delivery_attempts|8|error_code|character varying(80)|f|",
        "delivery_attempts|9|finished_at|timestamp with time zone|f|",
        "delivery_attempts|10|created_at|timestamp with time zone|t|clock_timestamp()",
    };

    public static IReadOnlySet<string> Constraints { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "notifications|ck_notifications_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "notifications|ck_notifications_kind|CHECK (((kind)::text = ANY ((ARRAY['invitation'::character varying, 'reminder'::character varying, 'correction'::character varying, 'completion'::character varying, 'team_invite'::character varying])::text[])))",
        @"notifications|ck_notifications_last_error_code|CHECK (((last_error_code IS NULL) OR (((last_error_code)::text COLLATE ""C"") ~ '^[a-z0-9_]{1,80}$'::text)))",
        "notifications|ck_notifications_locale|CHECK (((locale)::text = ANY ((ARRAY['tr'::character varying, 'en'::character varying])::text[])))",
        "notifications|ck_notifications_payload_erased|CHECK ((((status)::text = ANY ((ARRAY['queued'::character varying, 'sending'::character varying])::text[])) = (protected_payload IS NOT NULL)))",
        "notifications|ck_notifications_payload_expires|CHECK (((protected_payload IS NULL) OR (payload_expires_at IS NOT NULL)))",
        "notifications|ck_notifications_reason|CHECK ((((status)::text <> ALL ((ARRAY['failed'::character varying, 'bounced'::character varying])::text[])) OR (last_error_code IS NOT NULL)))",
        "notifications|ck_notifications_sent|CHECK ((((status)::text <> ALL ((ARRAY['sent'::character varying, 'delivered'::character varying])::text[])) OR ((sent_at IS NOT NULL) AND (last_error_code IS NULL))))",
        $"notifications|ck_notifications_status|{Statuses}",
        "notifications|fk_automation_notifications_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "notifications|pk_notifications|PRIMARY KEY (id)",
        "notifications|uq_automation_notifications_dedup_key|UNIQUE (workspace_id, dedup_key)",
        "notifications|uq_automation_notifications_workspace_id|UNIQUE (workspace_id, id)",
        "delivery_attempts|ck_delivery_attempts_attempt_no|CHECK (((attempt_no >= 1) AND (attempt_no <= 20)))",
        @"delivery_attempts|ck_delivery_attempts_error_code|CHECK (((error_code IS NULL) OR (((error_code)::text COLLATE ""C"") ~ '^[a-z0-9_]{1,80}$'::text)))",
        "delivery_attempts|ck_delivery_attempts_failed_code|CHECK ((((status)::text <> 'failed'::text) OR (error_code IS NOT NULL)))",
        "delivery_attempts|ck_delivery_attempts_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "delivery_attempts|ck_delivery_attempts_open|CHECK ((((status)::text = 'sending'::text) = (finished_at IS NULL)))",
        $"delivery_attempts|ck_delivery_attempts_status|{Statuses}",
        "delivery_attempts|fk_automation_delivery_attempts_notification_id|FOREIGN KEY (workspace_id, notification_id) REFERENCES automation.notifications(workspace_id, id) ON DELETE RESTRICT",
        "delivery_attempts|fk_automation_delivery_attempts_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "delivery_attempts|pk_delivery_attempts|PRIMARY KEY (id)",
        "delivery_attempts|uq_automation_delivery_attempts_attempt|UNIQUE (workspace_id, notification_id, attempt_no)",
        "delivery_attempts|uq_automation_delivery_attempts_workspace_id|UNIQUE (workspace_id, id)",
    };

    public static IReadOnlySet<string> Indexes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "notifications|ix_automation_notifications_1|CREATE INDEX ix_automation_notifications_1 ON automation.notifications USING btree (workspace_id, status, created_at)",
        "notifications|pk_notifications|CREATE UNIQUE INDEX pk_notifications ON automation.notifications USING btree (id)",
        "notifications|uq_automation_notifications_dedup_key|CREATE UNIQUE INDEX uq_automation_notifications_dedup_key ON automation.notifications USING btree (workspace_id, dedup_key)",
        "notifications|uq_automation_notifications_workspace_id|CREATE UNIQUE INDEX uq_automation_notifications_workspace_id ON automation.notifications USING btree (workspace_id, id)",
        "delivery_attempts|pk_delivery_attempts|CREATE UNIQUE INDEX pk_delivery_attempts ON automation.delivery_attempts USING btree (id)",
        "delivery_attempts|uq_automation_delivery_attempts_attempt|CREATE UNIQUE INDEX uq_automation_delivery_attempts_attempt ON automation.delivery_attempts USING btree (workspace_id, notification_id, attempt_no)",
        "delivery_attempts|uq_automation_delivery_attempts_workspace_id|CREATE UNIQUE INDEX uq_automation_delivery_attempts_workspace_id ON automation.delivery_attempts USING btree (workspace_id, id)",
        "delivery_attempts|uq_delivery_attempts_possible_acceptance|CREATE UNIQUE INDEX uq_delivery_attempts_possible_acceptance ON automation.delivery_attempts USING btree (workspace_id, notification_id) WHERE (((status)::text <> 'failed'::text) OR ((error_code)::text = 'outcome_unknown'::text))",
    };

    /// <summary>The canonical <c>tenant_scope</c> policy (ADR-015 §9 rule 1).</summary>
    public static IReadOnlySet<string> Policies { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        $"notifications|{TenantScope}",
        $"delivery_attempts|{TenantScope}",
    };

    /// <summary>Table privileges of roles other than the owner: SELECT for the runtime role only.</summary>
    public static IReadOnlySet<string> TableGrants { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "notifications|docrelay_app|SELECT",
        "delivery_attempts|docrelay_app|SELECT",
    };

    /// <summary>Column privileges of the runtime role: never <c>created_at</c>, never an INSERT of <c>sent_at</c>, never an UPDATE of an identity, an address or a key.</summary>
    public static IReadOnlySet<string> ColumnGrants { get; } = new HashSet<string>(
        Insert("notifications", "id", "workspace_id", "collection_id", "kind", "delivery_address", "locale", "status", "dedup_key", "protected_payload", "payload_expires_at", "last_error_code")
            .Concat(Update("notifications", "status", "protected_payload", "last_error_code", "sent_at"))
            .Concat(Insert("delivery_attempts", "id", "workspace_id", "notification_id", "attempt_no", "provider", "provider_message_id", "status", "error_code", "finished_at"))
            .Concat(Update("delivery_attempts", "status", "error_code", "finished_at")), StringComparer.Ordinal);

    public static IReadOnlySet<string> Triggers { get; } = new HashSet<string>(StringComparer.Ordinal);

    public static IReadOnlySet<string> Functions { get; } = new HashSet<string>(StringComparer.Ordinal);

    private static IEnumerable<string> Insert(string table, params string[] columns) => columns.Select(c => $"{table}|{c}|docrelay_app|INSERT");

    private static IEnumerable<string> Update(string table, params string[] columns) => columns.Select(c => $"{table}|{c}|docrelay_app|UPDATE");
}
