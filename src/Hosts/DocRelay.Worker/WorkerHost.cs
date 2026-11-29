using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Modules;

namespace DocRelay.Worker;

/// <summary>
/// Composition root for the background host: module composition, the CQRS pipeline, the messaging building
/// block and the job runtime (F04, ADR-016). It is the only host that registers the System worker actor.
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

        builder.Services.AddDocRelayCqrs();
        builder.Services.AddDocRelayMessaging(builder.Configuration, durableIdempotency: false);
        builder.Services.AddDocRelayJobRuntime(builder.Configuration);
        builder.Services.AddHostedService<JobOrchestratorService>();

        return builder;
    }
}
