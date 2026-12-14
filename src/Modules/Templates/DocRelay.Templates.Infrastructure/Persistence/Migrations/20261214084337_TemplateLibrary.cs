using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.Templates.Infrastructure.Persistence.Migrations;

/// <summary>
/// T02 (design §6.1–§6.4, OD-T02-13 M1): <c>templates.templates</c>, <c>templates.template_versions</c> and
/// <c>templates.template_fields</c> with their keys, CHECKs, indexes and the partial unique open-draft index, modelled by
/// EF Core. Security is explicit, reviewed SQL in frozen scripts pinned by SHA-256 below: ENABLE + FORCE RLS with the
/// canonical PUBLIC <c>tenant_scope</c> policy on each table plus the restrictive draft-only policies (§6.4); the runtime
/// grants of §6.3 (column-level UPDATE only; no DELETE except on fields; no TRUNCATE); every foreign key, registry and
/// composite, <c>ON DELETE RESTRICT</c>, including the three-column published-version pointer. The <c>templates</c>
/// schema already exists (InitialSchema). Down drops the pointer key, then the tables (their policies, grants and keys).
/// </summary>
public partial class TemplateLibrary : Migration
{
    private const string Id = "20261214084337_TemplateLibrary";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(TemplateLibrary).Assembly, $"Templates/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.CreateTable(
            name: "template_fields",
            schema: "templates",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                template_version_id = table.Column<Guid>(type: "uuid", nullable: false),
                field_key = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                label = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                help_text = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                type = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                is_required = table.Column<bool>(type: "boolean", nullable: false),
                position = table.Column<int>(type: "integer", nullable: false),
                config = table.Column<string>(type: "jsonb", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_template_fields", x => x.id);
                table.UniqueConstraint("uq_templates_template_fields_field_key", x => new { x.workspace_id, x.template_version_id, x.field_key });
                table.UniqueConstraint("uq_templates_template_fields_position", x => new { x.workspace_id, x.template_version_id, x.position });
                table.UniqueConstraint("uq_templates_template_fields_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_template_fields_config", "jsonb_typeof(config) = 'object'");
                table.CheckConstraint("ck_template_fields_position", "position >= 0 AND position <= 99");
                table.CheckConstraint("ck_template_fields_type", "type IN ('file', 'short_text', 'long_text', 'number', 'date', 'single_choice')");
            });

        migrationBuilder.CreateTable(
            name: "template_versions",
            schema: "templates",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                template_id = table.Column<Guid>(type: "uuid", nullable: false),
                revision = table.Column<int>(type: "integer", nullable: false),
                status = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                configuration_version = table.Column<short>(type: "smallint", nullable: false, defaultValue: (short)1),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_template_versions", x => x.id);
                table.UniqueConstraint("uq_templates_template_versions_revision", x => new { x.workspace_id, x.template_id, x.revision });
                table.UniqueConstraint("uq_templates_template_versions_template_id", x => new { x.workspace_id, x.template_id, x.id });
                table.UniqueConstraint("uq_templates_template_versions_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_template_versions_configuration_version", "configuration_version = 1");
                table.CheckConstraint("ck_template_versions_published_at", "(status = 'draft') = (published_at IS NULL)");
                table.CheckConstraint("ck_template_versions_revision", "revision > 0");
                table.CheckConstraint("ck_template_versions_status", "status IN ('draft', 'published', 'archived')");
                table.CheckConstraint("ck_template_versions_version", "version > 0");
            });

        migrationBuilder.CreateTable(
            name: "templates",
            schema: "templates",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                status = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                current_published_version_id = table.Column<Guid>(type: "uuid", nullable: true),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_templates", x => x.id);
                table.UniqueConstraint("uq_templates_templates_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_templates_status", "status IN ('draft', 'published', 'archived')");
                table.CheckConstraint("ck_templates_version", "version > 0");
            });

        migrationBuilder.CreateIndex(
            name: "ix_templates_template_versions_1",
            schema: "templates",
            table: "template_versions",
            columns: new[] { "workspace_id", "template_id", "status" });

        migrationBuilder.CreateIndex(
            name: "ux_templates_template_versions_open_draft",
            schema: "templates",
            table: "template_versions",
            columns: new[] { "workspace_id", "template_id" },
            unique: true,
            filter: "status = 'draft'");

        migrationBuilder.CreateIndex(
            name: "ix_templates_templates_1",
            schema: "templates",
            table: "templates",
            columns: new[] { "workspace_id", "status", "updated_at", "id" },
            descending: new[] { false, false, true, true });

        migrationBuilder.Sql(Script("010_row_level_security.up.sql", "aa06cdd2dabcc2502a022984e02d5ea0609ee469f09c5e0ee3ceeb83ff5e9064"));
        migrationBuilder.Sql(Script("011_grants.up.sql", "bcafbf5280fc49e45d6490ba5ef90ee9f97df9a9a640633e569a61b08e20309e"));
        migrationBuilder.Sql(Script("012_foreign_keys.up.sql", "7fa2e0c50568110aaa95641f41257d4e655e29b31c59ba85671ed59362bd905a"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.DropForeignKey(
            name: "fk_templates_templates_current_published_version_id",
            schema: "templates",
            table: "templates");

        migrationBuilder.DropTable(
            name: "template_fields",
            schema: "templates");

        migrationBuilder.DropTable(
            name: "template_versions",
            schema: "templates");

        migrationBuilder.DropTable(
            name: "templates",
            schema: "templates");
    }
}
