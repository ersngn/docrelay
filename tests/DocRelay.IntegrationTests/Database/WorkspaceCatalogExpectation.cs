namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// The reviewed catalog contract of the <c>workspace</c> schema (ADR-015 §1 and §3: the product workspace registry),
/// owned by the tests and independent of the code under test: it is not built from a migration, its scripts or any
/// production SQL helper (P1-B). It was captured once from PostgreSQL 17 after migrating main <c>cec159e</c> and reviewed against
/// ADR-015: the registry row is visible to the runtime role only, through a policy on its own id, and the runtime role
/// may only read it. A deliberate schema or privilege change edits this file in the same reviewed change as the new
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
    };

    /// <summary>Every index: <c>table|name|definition</c> (partial-index predicates included).</summary>
    public static IReadOnlySet<string> Indexes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "workspaces|pk_workspaces|CREATE UNIQUE INDEX pk_workspaces ON workspace.workspaces USING btree (id)",
        "workspaces|uq_workspaces_slug|CREATE UNIQUE INDEX uq_workspaces_slug ON workspace.workspaces USING btree (slug)",
    };

    /// <summary>Every policy: <c>table|name|permissive|command|roles|using=…|check=…</c> (r = SELECT, a = INSERT, w = UPDATE, * = ALL).</summary>
    public static IReadOnlySet<string> Policies { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "workspaces|tenant_scope|true|*|docrelay_app|using=(id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
    };

    /// <summary>Every table privilege of a role other than the owner: <c>table|role|privilege</c>.</summary>
    public static IReadOnlySet<string> TableGrants { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "workspaces|docrelay_app|SELECT",
    };

    /// <summary>Every column privilege of a role other than the owner: <c>table|column|role|privilege</c>.</summary>
    public static IReadOnlySet<string> ColumnGrants { get; } = new HashSet<string>(StringComparer.Ordinal)
    {

    };
}
