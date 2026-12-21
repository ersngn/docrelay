namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// The reviewed catalog contract of the <c>audit</c> schema (U01 design §5.1; AP-1, AP-2, AP-3), owned by the tests and
/// independent of the code under test (P1-B): captured once from PostgreSQL 17.8 after migrating the U01-T01 branch and reviewed
/// against the design: the canonical <c>tenant_scope</c> policy (TO PUBLIC, ADR-015 §9 rule 1; rule 4 keeps every other role
/// away), SELECT and a 12-column INSERT for the runtime role only (no <c>created_at</c>, no UPDATE, DELETE, TRUNCATE, REFERENCES
/// or TRIGGER), the two ENABLE ALWAYS guard triggers and their invoker function (pinned search_path, no application role may
/// execute it), the registry FK and the two list indexes.
/// </summary>
internal static class AuditCatalogExpectation
{
    public const string Schema = "audit";

    /// <summary>Every column: <c>table|position|name|type|not null|default</c>; <c>created_at</c> defaults to the database clock.</summary>
    public static IReadOnlySet<string> Columns { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "audit_events|1|id|uuid|t|",
        "audit_events|2|workspace_id|uuid|t|",
        "audit_events|3|source_event_id|uuid|t|",
        "audit_events|4|actor_type|character varying(48)|t|",
        "audit_events|5|actor_id|uuid|f|",
        "audit_events|6|action_code|character varying(100)|t|",
        "audit_events|7|resource_type|character varying(80)|t|",
        "audit_events|8|resource_id|uuid|f|",
        "audit_events|9|outcome|character varying(30)|t|",
        "audit_events|10|reason_code|character varying(100)|f|",
        "audit_events|11|correlation_id|uuid|t|",
        "audit_events|12|occurred_at|timestamp with time zone|t|",
        "audit_events|13|created_at|timestamp with time zone|t|clock_timestamp()",
    };

    /// <summary>Every constraint: the UUIDv7 id, the allow-list shapes (the catalog itself is in code), the registry FK, the tenant unique key.</summary>
    public static IReadOnlySet<string> Constraints { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        @"audit_events|ck_audit_events_action_code|CHECK ((((action_code)::text COLLATE ""C"") ~ '^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$'::text))",
        "audit_events|ck_audit_events_actor_type|CHECK (((actor_type)::text = ANY ((ARRAY['user'::character varying, 'recipient'::character varying, 'system'::character varying, 'platform_admin'::character varying])::text[])))",
        "audit_events|ck_audit_events_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "audit_events|ck_audit_events_outcome|CHECK (((outcome)::text = ANY ((ARRAY['success'::character varying, 'denied'::character varying, 'failure'::character varying])::text[])))",
        @"audit_events|ck_audit_events_reason_code|CHECK (((reason_code IS NULL) OR (((outcome)::text <> 'success'::text) AND (((reason_code)::text COLLATE ""C"") ~ '^[a-z][a-z0-9_.]*$'::text))))",
        @"audit_events|ck_audit_events_resource_type|CHECK ((((resource_type)::text COLLATE ""C"") ~ '^[a-z][a-z0-9_-]*$'::text))",
        "audit_events|fk_audit_audit_events_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "audit_events|pk_audit_events|PRIMARY KEY (id)",
        "audit_events|uq_audit_audit_events_workspace_id|UNIQUE (workspace_id, id)",
    };

    /// <summary>Every index: the list keyset, the <c>resourceId</c> filter, and the two unique keys (source event per workspace: exactly once).</summary>
    public static IReadOnlySet<string> Indexes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "audit_events|ix_audit_audit_events_1|CREATE INDEX ix_audit_audit_events_1 ON audit.audit_events USING btree (workspace_id, occurred_at DESC, id DESC)",
        "audit_events|ix_audit_audit_events_2|CREATE INDEX ix_audit_audit_events_2 ON audit.audit_events USING btree (workspace_id, resource_id, occurred_at DESC, id DESC)",
        "audit_events|pk_audit_events|CREATE UNIQUE INDEX pk_audit_events ON audit.audit_events USING btree (id)",
        "audit_events|uq_audit_audit_events_source_event|CREATE UNIQUE INDEX uq_audit_audit_events_source_event ON audit.audit_events USING btree (workspace_id, source_event_id)",
        "audit_events|uq_audit_audit_events_workspace_id|CREATE UNIQUE INDEX uq_audit_audit_events_workspace_id ON audit.audit_events USING btree (workspace_id, id)",
    };

    /// <summary>The canonical <c>tenant_scope</c> policy (ADR-015 §9 rule 1).</summary>
    public static IReadOnlySet<string> Policies { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "audit_events|tenant_scope|true|*|public|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
    };

    /// <summary>Table privileges of roles other than the owner: SELECT for the runtime role only (AP-1).</summary>
    public static IReadOnlySet<string> TableGrants { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "audit_events|docrelay_app|SELECT",
    };

    /// <summary>Column privileges: the 12-column INSERT of the runtime role; never <c>created_at</c> (AP-2).</summary>
    public static IReadOnlySet<string> ColumnGrants { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "audit_events|action_code|docrelay_app|INSERT",
        "audit_events|actor_id|docrelay_app|INSERT",
        "audit_events|actor_type|docrelay_app|INSERT",
        "audit_events|correlation_id|docrelay_app|INSERT",
        "audit_events|id|docrelay_app|INSERT",
        "audit_events|occurred_at|docrelay_app|INSERT",
        "audit_events|outcome|docrelay_app|INSERT",
        "audit_events|reason_code|docrelay_app|INSERT",
        "audit_events|resource_id|docrelay_app|INSERT",
        "audit_events|resource_type|docrelay_app|INSERT",
        "audit_events|source_event_id|docrelay_app|INSERT",
        "audit_events|workspace_id|docrelay_app|INSERT",
    };

    /// <summary>The two guard triggers, ENABLE ALWAYS (<c>A</c>), defence in depth (AP-3).</summary>
    public static IReadOnlySet<string> Triggers { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "audit_events|CREATE TRIGGER audit_events_no_truncate BEFORE TRUNCATE ON audit.audit_events FOR EACH STATEMENT EXECUTE FUNCTION audit.audit_events_append_only()|A",
        "audit_events|CREATE TRIGGER audit_events_no_update_delete BEFORE DELETE OR UPDATE ON audit.audit_events FOR EACH ROW EXECUTE FUNCTION audit.audit_events_append_only()|A",
    };

    /// <summary>The guard function: invoker (not SECURITY DEFINER), pinned search_path, reviewed body by digest, no application role may execute it.</summary>
    public static IReadOnlySet<string> Functions { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "audit_events_append_only|false|search_path=pg_catalog|c973931ece922932a3b1e80dc6a9fcde|",
    };
}
