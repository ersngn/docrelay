using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.Templates.Infrastructure.Persistence.Migrations;

/// <summary>
/// T03-T01 (design T03 §5, ADR-022): the version-level name snapshot (OD-T02-6), the state CHECKs
/// (<c>ck_template_versions_state</c> replaces <c>ck_template_versions_published_at</c>; <c>ck_templates_pointer_state</c>),
/// modelled by EF Core. Security is explicit, reviewed SQL in a frozen script pinned by SHA-256 below: the publish-aware
/// restrictive policies (<c>version_update_from_draft</c> replaces <c>version_update_draft_only</c>;
/// <c>template_pointer_published</c>), the T03 column grants, and the two guard triggers (template transitions; field writes
/// only on drafts). Down (development only) runs the down script first (its policy references <c>name</c>), then restores the
/// T02 columns and CHECKs.
/// </summary>
public partial class TemplatePublishing : Migration
{
    private const string Id = "20261218185644_TemplatePublishing";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(TemplatePublishing).Assembly, $"Templates/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.DropCheckConstraint(
            name: "ck_template_versions_published_at",
            schema: "templates",
            table: "template_versions");

        migrationBuilder.AddColumn<string>(
            name: "name",
            schema: "templates",
            table: "template_versions",
            type: "character varying(160)",
            maxLength: 160,
            nullable: true);

        migrationBuilder.AddCheckConstraint(
            name: "ck_templates_pointer_state",
            schema: "templates",
            table: "templates",
            sql: "(status = 'draft' AND current_published_version_id IS NULL) OR (status = 'published' AND current_published_version_id IS NOT NULL) OR status = 'archived'");

        migrationBuilder.AddCheckConstraint(
            name: "ck_template_versions_state",
            schema: "templates",
            table: "template_versions",
            sql: "(status = 'draft' AND published_at IS NULL AND name IS NULL) OR (status = 'published' AND published_at IS NOT NULL AND name IS NOT NULL)");

        migrationBuilder.Sql(Script("010_publishing_security.up.sql", "891d3f4a49ffc3464ad9948e77a571398c247fe121fd57a07a9b7689c24a8ccd"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_publishing_security.down.sql", "4bee6f6e01e1dd315b8808b0e8d86add6c94d27e8ecdc6146dd947e2c00b9468"));

        migrationBuilder.DropCheckConstraint(
            name: "ck_templates_pointer_state",
            schema: "templates",
            table: "templates");

        migrationBuilder.DropCheckConstraint(
            name: "ck_template_versions_state",
            schema: "templates",
            table: "template_versions");

        migrationBuilder.DropColumn(
            name: "name",
            schema: "templates",
            table: "template_versions");

        migrationBuilder.AddCheckConstraint(
            name: "ck_template_versions_published_at",
            schema: "templates",
            table: "template_versions",
            sql: "(status = 'draft') = (published_at IS NULL)");
    }
}
