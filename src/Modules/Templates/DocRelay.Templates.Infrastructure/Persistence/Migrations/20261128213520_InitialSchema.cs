using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DocRelay.Templates.Infrastructure.Persistence.Migrations;

/// <summary>
/// Creates the module schema, closes it to PUBLIC and lets only the runtime role use it (F02, ADR-013).
/// No tables: each table, its composite tenant keys, RLS policy and runtime grant arrive with the
/// module's own stories via <see cref="TenantMigrationBuilderExtensions"/>.
/// </summary>
public partial class InitialSchema : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.CreateModuleSchema(Persistence.TemplatesDbContext.SchemaName);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.RevokeModuleSchemaAccess(Persistence.TemplatesDbContext.SchemaName);
}
