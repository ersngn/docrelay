using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DocRelay.Exports.Infrastructure.Persistence;

/// <summary>Used only by <c>dotnet ef migrations add</c>; never opens a connection.</summary>
internal sealed class ExportsDbContextDesignTimeFactory : IDesignTimeDbContextFactory<ExportsDbContext>
{
    public ExportsDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<ExportsDbContext>()
            .UseModuleNpgsql(DesignTimeConnection.Placeholder, ExportsDbContext.SchemaName)
            .Options;
        return new(options, new WorkspaceScope());
    }
}
