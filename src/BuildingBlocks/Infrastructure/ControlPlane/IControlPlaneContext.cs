using Microsoft.EntityFrameworkCore;

namespace DocRelay.BuildingBlocks.Infrastructure.ControlPlane;

/// <summary>A module context that runs on the control-plane data source and joins every control-plane transaction.</summary>
public interface IControlPlaneContext
{
    DbContext Context { get; }
}

internal sealed class ControlPlaneContext<TContext>(TContext context) : IControlPlaneContext
    where TContext : DbContext
{
    public DbContext Context => context;
}
