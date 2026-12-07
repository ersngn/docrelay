using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DocRelay.Access.Infrastructure.Persistence.Migrations;

/// <summary>
/// Creates the module schema, closes it to PUBLIC and lets only the runtime role use it (F02, ADR-013). No tables: each
/// table, its composite tenant keys, RLS policy and runtime grant arrive with the module's own stories. The SQL is frozen
/// in versioned, hash-pinned scripts (P1-A).
/// </summary>
public partial class InitialSchema : Migration
{
    private const string Id = "20261128213522_InitialSchema";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(InitialSchema).Assembly, $"Access/Migrations/{Id}/{name}", sha256);

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_module_schema.up.sql", "644013bdeb8ea23164b443f4981f51f52a03786987cb0c91626b75874329aa59"));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_module_schema.down.sql", "f5e4d1d1de05a99f4bfde852318e9b2ab76d795ac48fe0edf2302ec97aea0c2e"));
    }
}
