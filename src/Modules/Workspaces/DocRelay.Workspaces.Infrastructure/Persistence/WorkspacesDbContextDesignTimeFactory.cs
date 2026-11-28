using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DocRelay.Workspaces.Infrastructure.Persistence;

/// <summary>Used only by <c>dotnet ef migrations add</c>; never opens a connection.</summary>
internal sealed class WorkspacesDbContextDesignTimeFactory : IDesignTimeDbContextFactory<WorkspacesDbContext>
{
    public WorkspacesDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<WorkspacesDbContext>()
            .UseModuleNpgsql(DesignTimeConnection.Placeholder, WorkspacesDbContext.SchemaName)
            .Options;
        return new(options, new WorkspaceScope());
    }
}
