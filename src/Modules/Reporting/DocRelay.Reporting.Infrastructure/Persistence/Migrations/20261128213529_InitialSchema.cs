using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DocRelay.Reporting.Infrastructure.Persistence.Migrations;

/// <summary>
/// Creates the module schema, closes it to PUBLIC and lets only the runtime role use it (F02, ADR-013). No tables: each
/// table, its composite tenant keys, RLS policy and runtime grant arrive with the module's own stories. The SQL is frozen
/// in versioned, hash-pinned scripts (P1-A).
/// </summary>
public partial class InitialSchema : Migration
{
    private const string Id = "20261128213529_InitialSchema";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(InitialSchema).Assembly, $"Reporting/Migrations/{Id}/{name}", sha256);

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_module_schema.up.sql", "779ccefb537775bd92b3529615b9177dfabb4123e8d97b30f9525acff4e4ac02"));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_module_schema.down.sql", "a04b73d7ed04548d842dba09597ac3619a3600bf29110ee44cc8bd57303f9ada"));
    }
}
