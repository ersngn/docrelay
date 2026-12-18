namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// The reviewed catalog contract of the <c>templates</c> schema (T02 design §6.1–§6.4; GRT-1, GRT-2 and KEY-FK at catalog
/// level), owned by the tests and independent of the code under test: it is not built from the migration, its scripts or
/// any production helper (P1-B). Captured once from PostgreSQL 17.8 after migrating the T02-T01 branch and reviewed against
/// the design: the three tables with exactly the designed columns, CHECKs, keys and indexes (the partial unique open-draft
/// index; no default on <c>config</c>, O-T02-6); every foreign key, registry and composite (the three-column
/// published-version pointer included), <c>ON DELETE RESTRICT</c>; the canonical <c>tenant_scope</c> policy plus exactly the
/// five restrictive draft-only policies of §6.4; the runtime grants of §6.3 with column-level UPDATE only (OD-T02-13 M1:
/// <c>description</c> on <c>template_versions</c>), DELETE on fields only, no TRUNCATE. A deliberate change edits this file
/// in the same reviewed change as the migration.
/// <para>T03-T01 (design T03 §5, captured after migrating <c>20261218185644_TemplatePublishing</c> and reviewed against the
/// design): the version name snapshot column; <c>ck_template_versions_state</c> replacing
/// <c>ck_template_versions_published_at</c>; <c>ck_templates_pointer_state</c>; <c>version_update_from_draft</c> replacing
/// <c>version_update_draft_only</c>; <c>template_pointer_published</c>; the T03 column grants; the two guard triggers
/// (<see cref="Triggers"/>, <see cref="TriggerFunctions"/>).</para>
/// </summary>
internal static class TemplatesCatalogExpectation
{
    public const string Schema = "templates";

    /// <summary>The RESTRICTIVE policies set aside by the one-policy rule (their exact text is in <see cref="Policies"/>).</summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> RestrictivePolicies { get; } = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
    {
        ["templates.templates"] = new HashSet<string>(StringComparer.Ordinal) { "template_insert_draft_only", "template_pointer_published" },
        ["templates.template_versions"] = new HashSet<string>(StringComparer.Ordinal) { "version_insert_draft_only", "version_update_from_draft" },
        ["templates.template_fields"] = new HashSet<string>(StringComparer.Ordinal) { "fields_of_draft_only_insert", "fields_of_draft_only_delete" },
    };

    /// <summary>Every column: <c>table|position|name|type|not null|default</c> (PostgreSQL deparse).</summary>
    public static IReadOnlySet<string> Columns { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "template_fields|10|config|jsonb|t|",
        "template_fields|11|created_at|timestamp with time zone|t|",
        "template_fields|1|id|uuid|t|",
        "template_fields|2|workspace_id|uuid|t|",
        "template_fields|3|template_version_id|uuid|t|",
        "template_fields|4|field_key|character varying(80)|t|",
        "template_fields|5|label|character varying(160)|t|",
        "template_fields|6|help_text|character varying(2000)|f|",
        "template_fields|7|type|character varying(48)|t|",
        "template_fields|8|is_required|boolean|t|",
        "template_fields|9|position|integer|t|",
        "template_versions|10|created_at|timestamp with time zone|t|",
        "template_versions|1|id|uuid|t|",
        "template_versions|2|workspace_id|uuid|t|",
        "template_versions|3|template_id|uuid|t|",
        "template_versions|4|revision|integer|t|",
        "template_versions|5|status|character varying(48)|t|",
        "template_versions|6|published_at|timestamp with time zone|f|",
        "template_versions|7|configuration_version|smallint|t|1",
        "template_versions|8|version|bigint|t|1",
        "template_versions|9|description|character varying(2000)|f|",
        "template_versions|11|name|character varying(160)|f|",
        "templates|1|id|uuid|t|",
        "templates|2|workspace_id|uuid|t|",
        "templates|3|name|character varying(160)|t|",
        "templates|4|status|character varying(48)|t|",
        "templates|5|current_published_version_id|uuid|f|",
        "templates|6|version|bigint|t|1",
        "templates|7|created_at|timestamp with time zone|t|",
        "templates|8|updated_at|timestamp with time zone|t|",
    };

    /// <summary>Every constraint: <c>table|name|definition</c>.</summary>
    public static IReadOnlySet<string> Constraints { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "template_fields|ck_template_fields_config|CHECK ((jsonb_typeof(config) = 'object'::text))",
        "template_fields|ck_template_fields_position|CHECK (((\"position\" >= 0) AND (\"position\" <= 99)))",
        "template_fields|ck_template_fields_type|CHECK (((type)::text = ANY ((ARRAY['file'::character varying, 'short_text'::character varying, 'long_text'::character varying, 'number'::character varying, 'date'::character varying, 'single_choice'::character varying])::text[])))",
        "template_fields|fk_templates_template_fields_template_version_id|FOREIGN KEY (workspace_id, template_version_id) REFERENCES templates.template_versions(workspace_id, id) ON DELETE RESTRICT",
        "template_fields|fk_templates_template_fields_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "template_fields|pk_template_fields|PRIMARY KEY (id)",
        "template_fields|uq_templates_template_fields_field_key|UNIQUE (workspace_id, template_version_id, field_key)",
        "template_fields|uq_templates_template_fields_position|UNIQUE (workspace_id, template_version_id, \"position\")",
        "template_fields|uq_templates_template_fields_workspace_id|UNIQUE (workspace_id, id)",
        "template_versions|ck_template_versions_configuration_version|CHECK ((configuration_version = 1))",
        "template_versions|ck_template_versions_state|CHECK (((((status)::text = 'draft'::text) AND (published_at IS NULL) AND (name IS NULL)) OR (((status)::text = 'published'::text) AND (published_at IS NOT NULL) AND (name IS NOT NULL))))",
        "template_versions|ck_template_versions_revision|CHECK ((revision > 0))",
        "template_versions|ck_template_versions_status|CHECK (((status)::text = ANY ((ARRAY['draft'::character varying, 'published'::character varying, 'archived'::character varying])::text[])))",
        "template_versions|ck_template_versions_version|CHECK ((version > 0))",
        "template_versions|fk_templates_template_versions_template_id|FOREIGN KEY (workspace_id, template_id) REFERENCES templates.templates(workspace_id, id) ON DELETE RESTRICT",
        "template_versions|fk_templates_template_versions_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "template_versions|pk_template_versions|PRIMARY KEY (id)",
        "template_versions|uq_templates_template_versions_revision|UNIQUE (workspace_id, template_id, revision)",
        "template_versions|uq_templates_template_versions_template_id|UNIQUE (workspace_id, template_id, id)",
        "template_versions|uq_templates_template_versions_workspace_id|UNIQUE (workspace_id, id)",
        "templates|ck_templates_status|CHECK (((status)::text = ANY ((ARRAY['draft'::character varying, 'published'::character varying, 'archived'::character varying])::text[])))",
        "templates|ck_templates_version|CHECK ((version > 0))",
        "templates|ck_templates_pointer_state|CHECK (((((status)::text = 'draft'::text) AND (current_published_version_id IS NULL)) OR (((status)::text = 'published'::text) AND (current_published_version_id IS NOT NULL)) OR ((status)::text = 'archived'::text)))",
        "templates|fk_templates_templates_current_published_version_id|FOREIGN KEY (workspace_id, id, current_published_version_id) REFERENCES templates.template_versions(workspace_id, template_id, id) ON DELETE RESTRICT",
        "templates|fk_templates_templates_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "templates|pk_templates|PRIMARY KEY (id)",
        "templates|uq_templates_templates_workspace_id|UNIQUE (workspace_id, id)",
    };

    /// <summary>Every index: <c>table|name|definition</c>.</summary>
    public static IReadOnlySet<string> Indexes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "template_fields|pk_template_fields|CREATE UNIQUE INDEX pk_template_fields ON templates.template_fields USING btree (id)",
        "template_fields|uq_templates_template_fields_field_key|CREATE UNIQUE INDEX uq_templates_template_fields_field_key ON templates.template_fields USING btree (workspace_id, template_version_id, field_key)",
        "template_fields|uq_templates_template_fields_position|CREATE UNIQUE INDEX uq_templates_template_fields_position ON templates.template_fields USING btree (workspace_id, template_version_id, \"position\")",
        "template_fields|uq_templates_template_fields_workspace_id|CREATE UNIQUE INDEX uq_templates_template_fields_workspace_id ON templates.template_fields USING btree (workspace_id, id)",
        "template_versions|ix_templates_template_versions_1|CREATE INDEX ix_templates_template_versions_1 ON templates.template_versions USING btree (workspace_id, template_id, status)",
        "template_versions|pk_template_versions|CREATE UNIQUE INDEX pk_template_versions ON templates.template_versions USING btree (id)",
        "template_versions|uq_templates_template_versions_revision|CREATE UNIQUE INDEX uq_templates_template_versions_revision ON templates.template_versions USING btree (workspace_id, template_id, revision)",
        "template_versions|uq_templates_template_versions_template_id|CREATE UNIQUE INDEX uq_templates_template_versions_template_id ON templates.template_versions USING btree (workspace_id, template_id, id)",
        "template_versions|uq_templates_template_versions_workspace_id|CREATE UNIQUE INDEX uq_templates_template_versions_workspace_id ON templates.template_versions USING btree (workspace_id, id)",
        "template_versions|ux_templates_template_versions_open_draft|CREATE UNIQUE INDEX ux_templates_template_versions_open_draft ON templates.template_versions USING btree (workspace_id, template_id) WHERE ((status)::text = 'draft'::text)",
        "templates|ix_templates_templates_1|CREATE INDEX ix_templates_templates_1 ON templates.templates USING btree (workspace_id, status, updated_at DESC, id DESC)",
        "templates|pk_templates|CREATE UNIQUE INDEX pk_templates ON templates.templates USING btree (id)",
        "templates|uq_templates_templates_workspace_id|CREATE UNIQUE INDEX uq_templates_templates_workspace_id ON templates.templates USING btree (workspace_id, id)",
    };

    /// <summary>Every policy: <c>table|name|permissive|command|roles|using=…|check=…</c>.</summary>
    public static IReadOnlySet<string> Policies { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "template_fields|fields_of_draft_only_delete|false|d|public|using=(EXISTS ( SELECT 1\n   FROM templates.template_versions v\n  WHERE ((v.workspace_id = template_fields.workspace_id) AND (v.id = template_fields.template_version_id) AND ((v.status)::text = 'draft'::text))))|check=<null>",
        "template_fields|fields_of_draft_only_insert|false|a|public|using=<null>|check=(EXISTS ( SELECT 1\n   FROM templates.template_versions v\n  WHERE ((v.workspace_id = template_fields.workspace_id) AND (v.id = template_fields.template_version_id) AND ((v.status)::text = 'draft'::text))))",
        "template_fields|tenant_scope|true|*|public|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
        "template_versions|tenant_scope|true|*|public|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
        "template_versions|version_insert_draft_only|false|a|public|using=<null>|check=(((status)::text = 'draft'::text) AND (published_at IS NULL))",
        "template_versions|version_update_from_draft|false|w|public|using=((status)::text = 'draft'::text)|check=((((status)::text = 'draft'::text) AND (published_at IS NULL) AND (name IS NULL)) OR (((status)::text = 'published'::text) AND (published_at IS NOT NULL) AND (name IS NOT NULL)))",
        "templates|template_insert_draft_only|false|a|public|using=<null>|check=(((status)::text = 'draft'::text) AND (current_published_version_id IS NULL))",
        "templates|template_pointer_published|false|w|public|using=true|check=((current_published_version_id IS NULL) OR (EXISTS ( SELECT 1\n   FROM templates.template_versions v\n  WHERE ((v.workspace_id = templates.workspace_id) AND (v.template_id = templates.id) AND (v.id = templates.current_published_version_id) AND ((v.status)::text = 'published'::text)))))",
        "templates|tenant_scope|true|*|public|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
    };

    /// <summary>Table privileges of roles other than the owner.</summary>
    public static IReadOnlySet<string> TableGrants { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "template_fields|docrelay_app|DELETE",
        "template_fields|docrelay_app|INSERT",
        "template_fields|docrelay_app|SELECT",
        "template_versions|docrelay_app|INSERT",
        "template_versions|docrelay_app|SELECT",
        "templates|docrelay_app|INSERT",
        "templates|docrelay_app|SELECT",
    };

    /// <summary>Column privileges of roles other than the owner.</summary>
    public static IReadOnlySet<string> ColumnGrants { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "template_versions|description|docrelay_app|UPDATE",
        "template_versions|name|docrelay_app|UPDATE",
        "template_versions|published_at|docrelay_app|UPDATE",
        "template_versions|status|docrelay_app|UPDATE",
        "template_versions|version|docrelay_app|UPDATE",
        "templates|current_published_version_id|docrelay_app|UPDATE",
        "templates|name|docrelay_app|UPDATE",
        "templates|status|docrelay_app|UPDATE",
        "templates|updated_at|docrelay_app|UPDATE",
        "templates|version|docrelay_app|UPDATE",
    };

    /// <summary>T03: every non-internal trigger of the schema: <c>table|definition|enabled</c> (<c>A</c> = ENABLE ALWAYS).</summary>
    public static IReadOnlySet<string> Triggers { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "template_fields|CREATE TRIGGER guard_field_write BEFORE INSERT OR DELETE ON templates.template_fields FOR EACH ROW EXECUTE FUNCTION templates.guard_field_write()|A",
        "templates|CREATE TRIGGER guard_template_transition BEFORE UPDATE ON templates.templates FOR EACH ROW EXECUTE FUNCTION templates.guard_template_transition()|A",
    };

    /// <summary>
    /// T03: every function of the schema: <c>name|security definer|config|md5(source)|application roles with EXECUTE</c>. The
    /// digests pin the reviewed bodies of the frozen script (design T03 §5.3, §5.4).
    /// </summary>
    public static IReadOnlySet<string> TriggerFunctions { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "guard_field_write|false|search_path=pg_catalog|66305645eaaee68f24ab0bca990e5c9b|",
        "guard_template_transition|false|search_path=pg_catalog|19cc58061eede243b15650c653d9cb5b|",
    };
}
