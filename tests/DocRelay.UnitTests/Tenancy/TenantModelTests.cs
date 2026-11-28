using DocRelay.Api;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Contacts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.UnitTests.Tenancy;

/// <summary>Model-building rules of TenantDbContext and the DI registration contract (no database needed).</summary>
public sealed class TenantModelTests
{
    private const string NoConnection = "Host=design-time.invalid;Database=unit";

    [Fact]
    public void Entity_with_workspace_id_that_is_not_a_tenant_row_fails_model_building()
    {
        using var context = new UnfilteredWorkspaceContext();

        var error = Assert.Throws<InvalidOperationException>(() => context.Model);
        Assert.Contains("does not implement ITenantRow", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Tenant_hierarchy_gets_the_filter_on_its_root_only()
    {
        using var context = new HierarchyContext();

        var root = context.Model.FindEntityType(typeof(TenantRoot))!;
        var derived = context.Model.FindEntityType(typeof(TenantDerived))!;
        Assert.Contains(TenantDbContext.TenantFilterName, root.GetDeclaredQueryFilters().Select(f => f.Key));
        Assert.Empty(derived.GetDeclaredQueryFilters());
        Assert.Equal("workspace_id", root.FindProperty(nameof(ITenantRow.WorkspaceId))!.GetColumnName());
    }

    [Fact]
    public void Tenant_row_with_owned_type_builds()
    {
        using var context = new OwnedContext();

        var owner = context.Model.FindEntityType(typeof(TenantWithOwned))!;
        Assert.Contains(TenantDbContext.TenantFilterName, owner.GetDeclaredQueryFilters().Select(f => f.Key));
    }

    [Fact]
    public void Tenant_contexts_are_scoped_and_never_pooled()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        foreach (var module in ApiModuleCatalog.Modules)
        {
            module.AddServices(services, configuration);
        }

        Assert.Equal(ServiceLifetime.Scoped, services.Single(d => d.ServiceType == typeof(ContactsDbContext)).Lifetime);
        Assert.Equal(ServiceLifetime.Scoped, services.Single(d => d.ServiceType == typeof(DbContextOptions<ContactsDbContext>)).Lifetime);
        Assert.Equal(ServiceLifetime.Scoped, services.Single(d => d.ServiceType == typeof(IWorkspaceScope)).Lifetime);
        Assert.Equal(ServiceLifetime.Singleton, services.Single(d => d.ServiceType == typeof(RuntimeDataSource)).Lifetime);
        Assert.DoesNotContain(services, d => d.ServiceType.Name.Contains("DbContextPool", StringComparison.Ordinal));
    }

    [Fact]
    public void Runtime_data_source_forces_safe_settings_without_connecting()
    {
        using var source = RuntimeDataSource.Create(NoConnection + ";Include Error Detail=true;Log Parameters=true;Enlist=true;No Reset On Close=true");

        var effective = RuntimeDataSource.EffectiveSettings(source);
        Assert.False(effective.IncludeErrorDetail);
        Assert.False(effective.LogParameters);
        Assert.False(effective.Enlist);
        Assert.False(effective.NoResetOnClose);
        Assert.False(effective.Multiplexing);
    }

    // ---- test models --------------------------------------------------------------------------------

    private static DbContextOptions<T> Options<T>() where T : DbContext =>
        new DbContextOptionsBuilder<T>().UseModuleNpgsql(NoConnection, "unit_model").Options;

    private sealed class NotATenantRow
    {
        public Guid Id { get; set; }

        public Guid WorkspaceId { get; set; }
    }

    private sealed class UnfilteredWorkspaceContext() : TenantDbContext(Options<UnfilteredWorkspaceContext>(), new WorkspaceScope())
    {
        public override string Schema => "unit_model";

        protected override void ConfigureModel(ModelBuilder modelBuilder) => modelBuilder.Entity<NotATenantRow>();
    }

    private class TenantRoot : ITenantRow
    {
        public Guid Id { get; set; }

        public Guid WorkspaceId { get; set; }
    }

    private sealed class TenantDerived : TenantRoot
    {
        public string Extra { get; set; } = "";
    }

    private sealed class HierarchyContext() : TenantDbContext(Options<HierarchyContext>(), new WorkspaceScope())
    {
        public override string Schema => "unit_model";

        protected override void ConfigureModel(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<TenantRoot>();
            modelBuilder.Entity<TenantDerived>();
        }
    }

    private sealed class Address
    {
        public string City { get; set; } = "";
    }

    private sealed class TenantWithOwned : ITenantRow
    {
        public Guid Id { get; set; }

        public Guid WorkspaceId { get; set; }

        public Address Address { get; set; } = new();
    }

    private sealed class OwnedContext() : TenantDbContext(Options<OwnedContext>(), new WorkspaceScope())
    {
        public override string Schema => "unit_model";

        protected override void ConfigureModel(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<TenantWithOwned>().OwnsOne(x => x.Address);
    }
}
