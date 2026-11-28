using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DocRelay.Billing.Infrastructure.Persistence;

/// <summary>Used only by <c>dotnet ef migrations add</c>; never opens a connection.</summary>
internal sealed class BillingDbContextDesignTimeFactory : IDesignTimeDbContextFactory<BillingDbContext>
{
    public BillingDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<BillingDbContext>()
            .UseModuleNpgsql(DesignTimeConnection.Placeholder, BillingDbContext.SchemaName)
            .Options;
        return new(options, new WorkspaceScope());
    }
}
