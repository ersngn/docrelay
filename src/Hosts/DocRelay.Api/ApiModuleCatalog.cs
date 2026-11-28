using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Modules;

namespace DocRelay.Api;

/// <summary>Explicit module composition for the HTTP host. Adding a module is a reviewed code change.</summary>
public static class ApiModuleCatalog
{
    public static IReadOnlyList<IModule> Modules { get; } =
    [
        new Identity.Infrastructure.IdentityModule(),
        new Workspaces.Infrastructure.WorkspacesModule(),
        new Contacts.Infrastructure.ContactsModule(),
        new Templates.Infrastructure.TemplatesModule(),
        new Collections.Infrastructure.CollectionsModule(),
        new Access.Infrastructure.AccessModule(),
        new Documents.Infrastructure.DocumentsModule(),
        new Automation.Infrastructure.AutomationModule(),
        new Billing.Infrastructure.BillingModule(),
        new Exports.Infrastructure.ExportsModule(),
        new Audit.Infrastructure.AuditModule(),
        new Reporting.Infrastructure.ReportingModule(),
    ];

    public static IReadOnlyList<IEndpointModule> Endpoints { get; } =
    [
        new Identity.Endpoints.IdentityEndpoints(),
        new Workspaces.Endpoints.WorkspacesEndpoints(),
        new Contacts.Endpoints.ContactsEndpoints(),
        new Templates.Endpoints.TemplatesEndpoints(),
        new Collections.Endpoints.CollectionsEndpoints(),
        new Access.Endpoints.AccessEndpoints(),
        new Documents.Endpoints.DocumentsEndpoints(),
        new Automation.Endpoints.AutomationEndpoints(),
        new Billing.Endpoints.BillingEndpoints(),
        new Exports.Endpoints.ExportsEndpoints(),
        new Audit.Endpoints.AuditEndpoints(),
        new Reporting.Endpoints.ReportingEndpoints(),
    ];
}
