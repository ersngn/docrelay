using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DocRelay.Workspaces.Infrastructure.Persistence.Migrations;

/// <summary>
/// Creates the module schema, closes it to PUBLIC and lets only the runtime role use it (F02, ADR-013). No tables: each
/// table, its composite tenant keys, RLS policy and runtime grant arrive with the module's own stories. The SQL is frozen
/// in versioned, hash-pinned scripts (P1-A).
/// </summary>
public partial class InitialSchema : Migration
{
    private const string Id = "20261128213517_InitialSchema";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(InitialSchema).Assembly, $"Workspaces/Migrations/{Id}/{name}", sha256);

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_module_schema.up.sql", "d49853eb70d954849227a12287ea9b502a1aac097ef407fd64d6b597989de62d"));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_module_schema.down.sql", "9198ad0b90889167c82ed3ec4940fb7fea8931cab15fe916aae9d47320ac96dc"));
    }
}
