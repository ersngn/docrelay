using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DocRelay.Collections.Infrastructure.Persistence;

/// <summary>Used only by <c>dotnet ef migrations add</c>; never opens a connection.</summary>
internal sealed class CollectionsDbContextDesignTimeFactory : IDesignTimeDbContextFactory<CollectionsDbContext>
{
    public CollectionsDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<CollectionsDbContext>()
            .UseModuleNpgsql(DesignTimeConnection.Placeholder, CollectionsDbContext.SchemaName)
            .Options;
        return new(options, new WorkspaceScope());
    }
}
