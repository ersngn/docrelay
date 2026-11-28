using DocRelay.BuildingBlocks.Infrastructure.Modules;

namespace DocRelay.Worker;

/// <summary>
/// Composition root for the background host (outbox dispatch, scheduling). No hosted services yet:
/// outbox/job processing arrives with F04, so the worker currently only proves module composition.
/// </summary>
public static class WorkerHost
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

    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        foreach (var module in Modules)
        {
            module.AddServices(builder.Services, builder.Configuration);
        }

        return builder;
    }
}
