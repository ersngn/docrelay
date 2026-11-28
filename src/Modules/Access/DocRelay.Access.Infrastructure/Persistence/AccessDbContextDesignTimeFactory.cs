using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DocRelay.Access.Infrastructure.Persistence;

/// <summary>Used only by <c>dotnet ef migrations add</c>; never opens a connection.</summary>
internal sealed class AccessDbContextDesignTimeFactory : IDesignTimeDbContextFactory<AccessDbContext>
{
    public AccessDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<AccessDbContext>()
            .UseModuleNpgsql(DesignTimeConnection.Placeholder, AccessDbContext.SchemaName)
            .Options;
        return new(options, new WorkspaceScope());
    }
}
