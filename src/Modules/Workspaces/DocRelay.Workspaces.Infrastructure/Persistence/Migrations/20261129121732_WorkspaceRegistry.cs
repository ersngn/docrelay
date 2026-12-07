using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DocRelay.Workspaces.Infrastructure.Persistence.Migrations;

/// <summary>
/// W00 (ADR-015 §1): the tenant registry <c>workspace.workspaces</c>, exactly as Database Design §08 defines it,
/// plus the UUIDv7 id policy. Security is explicit, reviewed SQL:
/// <list type="bullet">
/// <item>ENABLE + FORCE RLS, with <c>tenant_scope</c> on <c>id</c> restricted to <c>docrelay_app</c> (never
/// <c>TO PUBLIC</c>: PERMISSIVE policies combine with OR, ADR-015 §3);</item>
/// <item>the runtime grant <b>SELECT only</b>. INSERT is granted by W01 (bootstrap) and UPDATE by W02.</item>
/// </list>
/// No rows are seeded: there is no system or synthetic workspace.
/// </summary>
public partial class WorkspaceRegistry : Migration
{
    private const string Id = "20261129121732_WorkspaceRegistry";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(WorkspaceRegistry).Assembly, $"Workspaces/Migrations/{Id}/{name}", sha256);

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.CreateTable(
            name: WorkspacesDbContext.RegistryTableName,
            schema: WorkspacesDbContext.SchemaName,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                slug = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                status = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false, defaultValueSql: "'active'"),
                locale = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                time_zone = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                billing_country = table.Column<string>(type: "char(2)", nullable: false),
                country_verified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                currency = table.Column<string>(type: "char(3)", nullable: false),
                region_code = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_workspaces", x => x.id);
                table.UniqueConstraint(WorkspacesDbContext.SlugUnique, x => x.slug);
                table.CheckConstraint(WorkspacesDbContext.IdNotEmptyCheck, "id <> '00000000-0000-0000-0000-000000000000'::uuid");
                table.CheckConstraint(WorkspacesDbContext.IdUuidV7Check, "COALESCE(uuid_extract_version(id), 0) = 7");
                table.CheckConstraint(WorkspacesDbContext.StatusCheck, "status IN ('active', 'suspended', 'deletion_pending', 'deleted')");
                table.CheckConstraint(WorkspacesDbContext.VersionCheck, "version > 0");
            });

        migrationBuilder.Sql(Script("010_registry_row_level_security.up.sql", "b9056e31709c3ecec9352b94031dda4395170b6857867f232d48fc4cd0e9491d"));
        migrationBuilder.Sql(Script("011_registry_runtime_grants.up.sql", "d031fd2453ea4ff2c4475320788ca09b7755a8564a1b8e633e7dc41963043d63"));
    }

    /// <summary>Dropping the table also drops its policy and grant. The schema stays (InitialSchema owns it).</summary>
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.DropTable(name: WorkspacesDbContext.RegistryTableName, schema: WorkspacesDbContext.SchemaName);
    }
}
