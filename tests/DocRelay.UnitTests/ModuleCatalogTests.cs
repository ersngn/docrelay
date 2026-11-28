using DocRelay.Api;
using DocRelay.Worker;

namespace DocRelay.UnitTests;

public sealed class ModuleCatalogTests
{
    // SAD §03 bounded contexts.
    private static readonly string[] ApprovedModules =
    [
        "Identity", "Workspaces", "Contacts", "Templates", "Collections", "Access",
        "Documents", "Automation", "Billing", "Exports", "Audit", "Reporting",
    ];

    [Fact]
    public void Api_registers_every_approved_module_exactly_once()
    {
        Assert.Equal(ApprovedModules, ApiModuleCatalog.Modules.Select(m => m.Name));
    }

    [Fact]
    public void Api_maps_endpoints_for_every_approved_module_exactly_once()
    {
        Assert.Equal(ApprovedModules, ApiModuleCatalog.Endpoints.Select(m => m.Name));
    }

    [Fact]
    public void Worker_registers_every_approved_module_exactly_once()
    {
        Assert.Equal(ApprovedModules, WorkerHost.Modules.Select(m => m.Name));
    }

    [Fact]
    public void Module_names_match_their_assembly()
    {
        var mismatched = ApiModuleCatalog.Modules.Select(m => (Type: m.GetType(), m.Name))
            .Concat(ApiModuleCatalog.Endpoints.Select(e => (Type: e.GetType(), e.Name)))
            .Concat(WorkerHost.Modules.Select(m => (Type: m.GetType(), m.Name)))
            .Where(x => !x.Type.Assembly.GetName().Name!.StartsWith($"DocRelay.{x.Name}.", StringComparison.Ordinal))
            .ToList();

        Assert.Empty(mismatched);
    }
}
