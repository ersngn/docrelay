using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.Workspaces.Infrastructure.Persistence.Migrations;

/// <summary>
/// W02-T01 (design W02.md §5.1, ADR-023): the nullable default reminder policy column with its CHECK (OD-W02-2), modelled by
/// EF Core, and the runtime role's column-level UPDATE grants on the registry and the settings in a frozen script pinned by
/// SHA-256 below (OD-W02-7). RLS is unchanged. Down (development only) revokes the grants first (they name the new column),
/// then drops the CHECK and the column.
/// </summary>
public partial class WorkspaceSettings : Migration
{
    private const string Id = "20261219100813_WorkspaceSettings";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(WorkspaceSettings).Assembly, $"Workspaces/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.AddColumn<Guid>(
            name: "default_reminder_policy_id",
            schema: "workspace",
            table: "settings",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddCheckConstraint(
            name: "ck_settings_default_reminder_policy_id",
            schema: "workspace",
            table: "settings",
            sql: "default_reminder_policy_id IS NULL OR (default_reminder_policy_id <> '00000000-0000-0000-0000-000000000000'::uuid AND COALESCE(uuid_extract_version(default_reminder_policy_id), 0) = 7)");

        migrationBuilder.Sql(Script("010_settings_grants.up.sql", "34bc78e55ba96a21eab85a1c5cd132341f219929664c5a09cc30e76f7f6c5bef"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_settings_grants.down.sql", "faa9dbe58ec19bcbfab870c85ef50388de85963a2b43616c3faf5bab535682de"));

        migrationBuilder.DropCheckConstraint(
            name: "ck_settings_default_reminder_policy_id",
            schema: "workspace",
            table: "settings");

        migrationBuilder.DropColumn(
            name: "default_reminder_policy_id",
            schema: "workspace",
            table: "settings");
    }
}
