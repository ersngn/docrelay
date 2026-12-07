using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DocRelay.Documents.Infrastructure.Persistence.Migrations;

/// <summary>
/// Creates the module schema, closes it to PUBLIC and lets only the runtime role use it (F02, ADR-013). No tables: each
/// table, its composite tenant keys, RLS policy and runtime grant arrive with the module's own stories. The SQL is frozen
/// in versioned, hash-pinned scripts (P1-A).
/// </summary>
public partial class InitialSchema : Migration
{
    private const string Id = "20261128213523_InitialSchema";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(InitialSchema).Assembly, $"Documents/Migrations/{Id}/{name}", sha256);

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_module_schema.up.sql", "580b55df2ec552b25de2b8d176868a748d53a64d342a4d1147a6690411eb4359"));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_module_schema.down.sql", "b108848388e45d67a087476f35a32c480d17ad0443004b0baa673447496d36a0"));
    }
}
