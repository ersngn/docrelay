using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DocRelay.Templates.Infrastructure.Persistence;

/// <summary>Used only by <c>dotnet ef migrations add</c>; never opens a connection.</summary>
internal sealed class TemplatesDbContextDesignTimeFactory : IDesignTimeDbContextFactory<TemplatesDbContext>
{
    public TemplatesDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<TemplatesDbContext>()
            .UseModuleNpgsql(DesignTimeConnection.Placeholder, TemplatesDbContext.SchemaName)
            .Options;
        return new(options, new WorkspaceScope());
    }
}
