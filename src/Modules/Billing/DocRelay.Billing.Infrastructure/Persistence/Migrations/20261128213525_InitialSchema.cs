using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DocRelay.Billing.Infrastructure.Persistence.Migrations;

/// <summary>
/// Creates the module schema, closes it to PUBLIC and lets only the runtime role use it (F02, ADR-013). No tables: each
/// table, its composite tenant keys, RLS policy and runtime grant arrive with the module's own stories. The SQL is frozen
/// in versioned, hash-pinned scripts (P1-A).
/// </summary>
public partial class InitialSchema : Migration
{
    private const string Id = "20261128213525_InitialSchema";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(InitialSchema).Assembly, $"Billing/Migrations/{Id}/{name}", sha256);

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_module_schema.up.sql", "da9dbc867442564a3dbc1f6d50ebd5b0944c34ca2f250123d7691fdc31959889"));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_module_schema.down.sql", "24d7c02d92f1ebb988583e38de012a9decab4fe37dc4b074b312ef5925691ae9"));
    }
}
