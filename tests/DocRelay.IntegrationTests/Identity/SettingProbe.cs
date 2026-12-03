using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// A control-plane context for executor tests: an Identity context without the command guard that reads what the
/// enlisted connection sees (the transaction-local user setting, the transaction id).
/// </summary>
internal sealed class SettingProbe(DbContext context) : IControlPlaneContext
{
    public DbContext Context => context;

    public static IdentityModuleDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<IdentityModuleDbContext>().UseModuleNpgsql("Host=enlisted-only", IdentityModuleDbContext.SchemaName).Options);

    public static async Task<string> UserSettingAsync(DbContext context, CancellationToken cancellationToken) =>
        (await context.Database.SqlQuery<string>($"SELECT coalesce(current_setting('app.user_id', true), '') AS \"Value\"")
            .ToListAsync(cancellationToken)).Single();
}
