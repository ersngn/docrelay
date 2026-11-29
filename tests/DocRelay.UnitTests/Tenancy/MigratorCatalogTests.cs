using DocRelay.Migrator;

namespace DocRelay.UnitTests.Tenancy;

public sealed class MigratorCatalogTests
{
    [Fact]
    public void Migrator_covers_every_module_once_with_control_plane_and_registry_first()
    {
        // Messaging is the technical schema (Database Design "12 domain modules + messaging"); it follows the
        // registry its tables reference (ADR-016).
        Assert.Equal(
            ["Identity", "Workspaces", "Messaging", "Contacts", "Templates", "Collections", "Access",
             "Documents", "Automation", "Billing", "Exports", "Audit", "Reporting"],
            MigrationRunner.Modules.Select(m => m.Module));
    }

    [Fact]
    public void Each_module_owns_a_distinct_schema_from_the_database_design()
    {
        Assert.Equal(
            ["identity", "workspace", "messaging", "contacts", "templates", "collections", "access",
             "documents", "automation", "billing", "exports", "audit", "reporting"],
            MigrationRunner.Modules.Select(m => m.Schema));
    }

    [Fact]
    public void Module_contexts_report_the_schema_they_are_registered_with()
    {
        foreach (var module in MigrationRunner.Modules)
        {
            using var context = module.CreateContext("Host=design-time.invalid;Database=unit");
            Assert.Equal(module.Schema, ((DocRelay.BuildingBlocks.Infrastructure.Persistence.ModuleDbContext)context).Schema);
        }
    }
}
