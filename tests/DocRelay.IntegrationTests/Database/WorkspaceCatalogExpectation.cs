namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// The reviewed catalog contract of the <c>workspace</c> schema (ADR-015 §1 and §3: the product workspace registry),
/// owned by the tests and independent of the code under test: it is not built from a migration, its scripts or any
/// production SQL helper (P1-B). It was captured once from PostgreSQL 17 after migrating main <c>cec159e</c> and reviewed against
/// ADR-015: the registry row is visible to the runtime role only, through a policy on its own id, and the runtime role
/// may only read it. Extended by W01 (captured from PostgreSQL 17.8 after migrating the W01 branch and reviewed against
/// ADR-015 §3 and Amendment A9): memberships and settings (tenant rows), creation_requests (control plane), the
/// control-plane directory policies and exactly the granted columns. A deliberate schema or privilege change edits this file in the same reviewed change as the new
/// migration.
/// </summary>
internal static class WorkspaceCatalogExpectation
{
    public const string Schema = "workspace";

    /// <summary>Every column: <c>table|position|name|type|not null|default</c> (PostgreSQL deparse).</summary>
    public static IReadOnlySet<string> Columns { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "workspaces|1|id|uuid|t|",
        "workspaces|2|name|character varying(160)|t|",
        "workspaces|3|slug|character varying(100)|t|",
        "workspaces|4|status|character varying(48)|t|'active'::character varying",
        "workspaces|5|locale|character varying(10)|t|",
        "workspaces|6|time_zone|character varying(80)|t|",
        "workspaces|7|billing_country|character(2)|t|",
        "workspaces|8|country_verified_at|timestamp with time zone|f|",
        "workspaces|9|currency|character(3)|t|",
        "workspaces|10|region_code|character varying(30)|t|",
        "workspaces|11|version|bigint|t|1",
        "workspaces|12|updated_at|timestamp with time zone|t|now()",
        "workspaces|13|created_at|timestamp with time zone|t|now()",
        // W01 (ADR-015 §3, Amendment A9): memberships, settings, creation_requests and the control-plane directory.
        "memberships|1|id|uuid|t|",
        "memberships|2|workspace_id|uuid|t|",
        "memberships|3|user_id|uuid|t|",
        "memberships|4|role|character varying(48)|t|",
        "memberships|5|status|character varying(48)|t|'active'::character varying",
        "memberships|6|can_download|boolean|t|false",
        "memberships|7|version|bigint|t|1",
        "memberships|8|updated_at|timestamp with time zone|t|now()",
        "memberships|9|created_at|timestamp with time zone|t|now()",
        "settings|1|id|uuid|t|",
        "settings|2|workspace_id|uuid|t|",
        "settings|3|default_access_policy|character varying(48)|t|'link_only'::character varying",
        "settings|4|owner_mfa_required|boolean|t|false",
        "settings|5|retention_days|integer|f|",
        "settings|6|link_ttl_hours|integer|f|",
        "settings|7|locale|character varying(10)|t|",
        "settings|8|version|bigint|t|1",
        "settings|9|updated_at|timestamp with time zone|t|now()",
        "settings|10|created_at|timestamp with time zone|t|now()",
        "settings|11|default_reminder_policy_id|uuid|f|", // W02 (ADR-023, OD-W02-2): only null until N02
        "creation_requests|1|id|uuid|t|",
        "creation_requests|2|user_id|uuid|t|",
        "creation_requests|3|idempotency_key|character varying(120)|t|",
        "creation_requests|4|request_hash|bytea|t|",
        "creation_requests|5|created_workspace_id|uuid|t|",
        "creation_requests|6|status|character varying(16)|t|'pending'::character varying",
        "creation_requests|7|status_code|smallint|f|",
        "creation_requests|8|lease_token|uuid|f|",
        "creation_requests|9|lease_until|timestamp with time zone|f|",
        "creation_requests|10|expires_at|timestamp with time zone|t|",
        "creation_requests|11|completed_at|timestamp with time zone|f|",
        "creation_requests|12|created_at|timestamp with time zone|t|now()",
    };

    /// <summary>Every constraint: <c>table|name|definition</c>.</summary>
    public static IReadOnlySet<string> Constraints { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "workspaces|ck_workspaces_id_not_empty|CHECK ((id <> '00000000-0000-0000-0000-000000000000'::uuid))",
        "workspaces|ck_workspaces_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "workspaces|ck_workspaces_status|CHECK (((status)::text = ANY ((ARRAY['active'::character varying, 'suspended'::character varying, 'deletion_pending'::character varying, 'deleted'::character varying])::text[])))",
        "workspaces|ck_workspaces_version|CHECK ((version > 0))",
        "workspaces|pk_workspaces|PRIMARY KEY (id)",
        "workspaces|uq_workspaces_slug|UNIQUE (slug)",
        // W01 (ADR-015 §3, Amendment A9): memberships, settings, creation_requests and the control-plane directory.
        "creation_requests|ck_creation_requests_completed|CHECK ((((status)::text <> 'completed'::text) OR ((status_code = 201) AND (completed_at IS NOT NULL))))",
        "creation_requests|ck_creation_requests_created_workspace_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(created_workspace_id))::integer, 0) = 7))",
        "creation_requests|ck_creation_requests_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "creation_requests|ck_creation_requests_idempotency_key|CHECK (((char_length((idempotency_key)::text) >= 16) AND (char_length((idempotency_key)::text) <= 120)))",
        "creation_requests|ck_creation_requests_lease|CHECK ((((status)::text <> 'pending'::text) OR ((lease_token IS NOT NULL) AND (lease_until IS NOT NULL))))",
        "creation_requests|ck_creation_requests_request_hash|CHECK ((octet_length(request_hash) = 32))",
        "creation_requests|ck_creation_requests_status|CHECK (((status)::text = ANY ((ARRAY['pending'::character varying, 'completed'::character varying, 'failed'::character varying])::text[])))",
        "creation_requests|pk_creation_requests|PRIMARY KEY (id)",
        "creation_requests|uq_creation_requests_created_workspace_id|UNIQUE (created_workspace_id)",
        "creation_requests|uq_creation_requests_user_key|UNIQUE (user_id, idempotency_key)",
        "memberships|ck_memberships_id_not_empty|CHECK ((id <> '00000000-0000-0000-0000-000000000000'::uuid))",
        "memberships|ck_memberships_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "memberships|ck_memberships_role|CHECK (((role)::text = ANY ((ARRAY['owner'::character varying, 'admin'::character varying, 'member'::character varying, 'viewer'::character varying])::text[])))",
        "memberships|ck_memberships_status|CHECK (((status)::text = ANY ((ARRAY['active'::character varying, 'suspended'::character varying, 'removed'::character varying])::text[])))",
        "memberships|ck_memberships_version|CHECK ((version > 0))",
        "memberships|pk_memberships|PRIMARY KEY (id)",
        "memberships|uq_memberships_workspace_id|UNIQUE (workspace_id, id)",
        "memberships|uq_memberships_workspace_user|UNIQUE (workspace_id, user_id)",
        "settings|ck_settings_default_reminder_policy_id|CHECK (((default_reminder_policy_id IS NULL) OR ((default_reminder_policy_id <> '00000000-0000-0000-0000-000000000000'::uuid) AND (COALESCE((uuid_extract_version(default_reminder_policy_id))::integer, 0) = 7))))",
        "settings|ck_settings_default_access_policy|CHECK (((default_access_policy)::text = ANY ((ARRAY['link_only'::character varying, 'email_otp'::character varying])::text[])))",
        "settings|ck_settings_id_not_empty|CHECK ((id <> '00000000-0000-0000-0000-000000000000'::uuid))",
        "settings|ck_settings_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "settings|ck_settings_link_ttl_hours|CHECK (((link_ttl_hours IS NULL) OR (link_ttl_hours > 0)))",
        "settings|ck_settings_retention_days|CHECK (((retention_days IS NULL) OR (retention_days > 0)))",
        "settings|ck_settings_version|CHECK ((version > 0))",
        "settings|pk_settings|PRIMARY KEY (id)",
        "settings|uq_settings_workspace|UNIQUE (workspace_id)",
        "settings|uq_settings_workspace_id|UNIQUE (workspace_id, id)",
        "memberships|fk_memberships_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "memberships|fk_memberships_users|FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE RESTRICT",
        "settings|fk_settings_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "creation_requests|fk_creation_requests_users|FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE RESTRICT",
    };

    /// <summary>Every index: <c>table|name|definition</c> (partial-index predicates included).</summary>
    public static IReadOnlySet<string> Indexes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "workspaces|pk_workspaces|CREATE UNIQUE INDEX pk_workspaces ON workspace.workspaces USING btree (id)",
        "workspaces|uq_workspaces_slug|CREATE UNIQUE INDEX uq_workspaces_slug ON workspace.workspaces USING btree (slug)",
        // W01 (ADR-015 §3, Amendment A9): memberships, settings, creation_requests and the control-plane directory.
        "creation_requests|pk_creation_requests|CREATE UNIQUE INDEX pk_creation_requests ON workspace.creation_requests USING btree (id)",
        "creation_requests|uq_creation_requests_created_workspace_id|CREATE UNIQUE INDEX uq_creation_requests_created_workspace_id ON workspace.creation_requests USING btree (created_workspace_id)",
        "creation_requests|uq_creation_requests_user_key|CREATE UNIQUE INDEX uq_creation_requests_user_key ON workspace.creation_requests USING btree (user_id, idempotency_key)",
        "memberships|pk_memberships|CREATE UNIQUE INDEX pk_memberships ON workspace.memberships USING btree (id)",
        "memberships|uq_memberships_workspace_id|CREATE UNIQUE INDEX uq_memberships_workspace_id ON workspace.memberships USING btree (workspace_id, id)",
        "memberships|uq_memberships_workspace_user|CREATE UNIQUE INDEX uq_memberships_workspace_user ON workspace.memberships USING btree (workspace_id, user_id)",
        "settings|pk_settings|CREATE UNIQUE INDEX pk_settings ON workspace.settings USING btree (id)",
        "settings|uq_settings_workspace|CREATE UNIQUE INDEX uq_settings_workspace ON workspace.settings USING btree (workspace_id)",
        "settings|uq_settings_workspace_id|CREATE UNIQUE INDEX uq_settings_workspace_id ON workspace.settings USING btree (workspace_id, id)",
        "creation_requests|ix_creation_requests_user_created_at|CREATE INDEX ix_creation_requests_user_created_at ON workspace.creation_requests USING btree (user_id, created_at)",
        "memberships|ix_memberships_user_status|CREATE INDEX ix_memberships_user_status ON workspace.memberships USING btree (user_id, status)",
        "memberships|ix_memberships_workspace_role_status|CREATE INDEX ix_memberships_workspace_role_status ON workspace.memberships USING btree (workspace_id, role, status)",
    };

    /// <summary>Every policy: <c>table|name|permissive|command|roles|using=…|check=…</c> (r = SELECT, a = INSERT, w = UPDATE, * = ALL).</summary>
    public static IReadOnlySet<string> Policies { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "workspaces|tenant_scope|true|*|docrelay_app|using=(id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
        // W01 (ADR-015 §3, Amendment A9): memberships, settings, creation_requests and the control-plane directory.
        "creation_requests|creation_request_self_select|true|r|docrelay_control|using=(user_id = (NULLIF(current_setting('app.user_id'::text, true), ''::text))::uuid)|check=<null>",
        "memberships|tenant_scope|true|*|docrelay_app|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
        "memberships|membership_self|true|r|docrelay_control|using=(user_id = (NULLIF(current_setting('app.user_id'::text, true), ''::text))::uuid)|check=<null>",
        "workspaces|workspace_member_directory|true|r|docrelay_control|using=(EXISTS ( SELECT 1\n   FROM workspace.memberships m\n  WHERE ((m.workspace_id = workspaces.id) AND (m.user_id = (NULLIF(current_setting('app.user_id'::text, true), ''::text))::uuid) AND ((m.status)::text = 'active'::text))))|check=<null>",
        "settings|tenant_scope|true|*|public|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
        "creation_requests|creation_request_self_insert|true|a|docrelay_control|using=<null>|check=((user_id = (NULLIF(current_setting('app.user_id'::text, true), ''::text))::uuid) AND ((status)::text = 'pending'::text))",
        "creation_requests|creation_request_self_update|true|w|docrelay_control|using=(user_id = (NULLIF(current_setting('app.user_id'::text, true), ''::text))::uuid)|check=((user_id = (NULLIF(current_setting('app.user_id'::text, true), ''::text))::uuid) AND ((status)::text = ANY ((ARRAY['pending'::character varying, 'completed'::character varying, 'failed'::character varying])::text[])))",
    };

    /// <summary>Every table privilege of a role other than the owner: <c>table|role|privilege</c>.</summary>
    public static IReadOnlySet<string> TableGrants { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "workspaces|docrelay_app|SELECT",
        // W01 (ADR-015 §3, Amendment A9): memberships, settings, creation_requests and the control-plane directory.
        "memberships|docrelay_app|INSERT",
        "memberships|docrelay_app|SELECT",
        "settings|docrelay_app|INSERT",
        "settings|docrelay_app|SELECT",
        "creation_requests|docrelay_control|SELECT",
    };

    /// <summary>Every column privilege of a role other than the owner: <c>table|column|role|privilege</c>.</summary>
    public static IReadOnlySet<string> ColumnGrants { get; } = new HashSet<string>(StringComparer.Ordinal)
    {

        // W01 (ADR-015 §3, Amendment A9): memberships, settings, creation_requests and the control-plane directory.
        "workspaces|id|docrelay_app|INSERT",
        "workspaces|id|docrelay_control|SELECT",
        "workspaces|name|docrelay_app|INSERT",
        "workspaces|name|docrelay_control|SELECT",
        "workspaces|slug|docrelay_app|INSERT",
        "workspaces|slug|docrelay_control|SELECT",
        "workspaces|status|docrelay_app|INSERT",
        "workspaces|status|docrelay_control|SELECT",
        "workspaces|locale|docrelay_app|INSERT",
        "workspaces|locale|docrelay_control|SELECT",
        "workspaces|time_zone|docrelay_app|INSERT",
        "workspaces|billing_country|docrelay_app|INSERT",
        "workspaces|currency|docrelay_app|INSERT",
        "workspaces|region_code|docrelay_app|INSERT",
        "memberships|workspace_id|docrelay_control|SELECT",
        "memberships|user_id|docrelay_control|SELECT",
        "memberships|role|docrelay_app|UPDATE",
        "memberships|role|docrelay_control|SELECT",
        "memberships|status|docrelay_app|UPDATE",
        "memberships|status|docrelay_control|SELECT",
        "memberships|can_download|docrelay_app|UPDATE",
        "memberships|version|docrelay_app|UPDATE",
        "memberships|updated_at|docrelay_app|UPDATE",
        "creation_requests|id|docrelay_control|INSERT",
        "creation_requests|user_id|docrelay_control|INSERT",
        "creation_requests|idempotency_key|docrelay_control|INSERT",
        "creation_requests|request_hash|docrelay_control|INSERT",
        "creation_requests|created_workspace_id|docrelay_control|INSERT",
        "creation_requests|status|docrelay_control|INSERT",
        "creation_requests|status|docrelay_control|UPDATE",
        "creation_requests|status_code|docrelay_control|UPDATE",
        "creation_requests|lease_token|docrelay_control|INSERT",
        "creation_requests|lease_token|docrelay_control|UPDATE",
        "creation_requests|lease_until|docrelay_control|INSERT",
        "creation_requests|lease_until|docrelay_control|UPDATE",
        "creation_requests|expires_at|docrelay_control|INSERT",
        "creation_requests|completed_at|docrelay_control|UPDATE",

        // W02 (ADR-023, OD-W02-7): column-level UPDATE on the registry (no billing country, verification or currency; no slug,
        // status or region) and on the settings (no retention, link TTL, MFA policy or locale).
        "workspaces|name|docrelay_app|UPDATE",
        "workspaces|locale|docrelay_app|UPDATE",
        "workspaces|time_zone|docrelay_app|UPDATE",
        "workspaces|version|docrelay_app|UPDATE",
        "workspaces|updated_at|docrelay_app|UPDATE",
        "settings|default_access_policy|docrelay_app|UPDATE",
        "settings|default_reminder_policy_id|docrelay_app|UPDATE",
        "settings|version|docrelay_app|UPDATE",
        "settings|updated_at|docrelay_app|UPDATE",
    };
}
