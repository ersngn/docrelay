using DocRelay.Automation.Infrastructure;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Outbound.Delivery;

namespace DocRelay.Worker;

/// <summary>
/// Composition root for the background host: module composition, the CQRS pipeline, the messaging building
/// block, the job runtime (F04, ADR-016), the Identity email relay (I01-T04) and the delivery of invitation emails (N01). It is the only host that
/// registers the System worker actor.
/// </summary>
public static class WorkerHost
{
    /// <summary>The API's session ring. The Worker does not use it and cannot reference the Endpoints building block; it only refuses to take it for the
    /// notification ring when the setting is present here too.</summary>
    private const string ApiKeyDirectorySetting = "Api:DataProtection:KeyDirectory";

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

        // Pool sizes of this host, and a shutdown timeout above the worst-case wait of a commit in flight (P1-D.2).
        builder.Services.AddSingleton(HostDatabaseLimits.Worker);
        builder.Services.Configure<HostOptions>(static o => o.ShutdownTimeout = HostDatabaseLimits.ShutdownTimeout);
        builder.Services.AddDocRelayCqrs();
        // List handlers are composed here too; the Worker never pages, so its cursor protector refuses (W01).
        builder.Services.AddSingleton<ICursorProtector, NoCursorProtector>();
        builder.Services.AddDocRelayMessaging(builder.Configuration, durableIdempotency: false);
        builder.Services.AddDocRelayJobRuntime(builder.Configuration);
        // Job types first (ADR-016 Amendment A2): an invalid declaration stops the start before any loop runs. Then the default lane's
        // loop, and one loop for every other lane a module registered a gate for.
        builder.Services.AddHostedService<JobRuntimeCheckService>();
        builder.Services.AddHostedService<JobOrchestratorService>();
        builder.Services.AddHostedService<JobLaneService>();
        // Consumer catch-up (ADR-016 Amendment A1, U01 design §5.4 step 1): the reviewed subscriptions, the same pair the
        // MessagingCatchUpAccess scheduler policies hard-code (a startup check and a catalog test keep them in step), and the loop.
        builder.Services.AddConsumerCatchUp(Audit.Contracts.AuditRequested.Name, Audit.Application.AuditRecorder.Consumer);
        builder.Services.AddHostedService<ConsumerCatchUpService>();
        // Identity email relay (I01-T04, ADR-015 Amendment A7): disabled and claiming nothing until SMTP, the mailer
        // connection, the relay settings and the API's key ring are all present and valid.
        builder.Services.AddIdentityEmailRelay(builder.Configuration, builder.Environment.EnvironmentName);
        builder.Services.AddHostedService<IdentityEmailRelayService>();
        // Invitation emails (N01): the send and expiry jobs and the gate of the email lane, closed until the switch, SMTP, the recipient origin and the
        // notification key ring are all in order.
        builder.Services.AddInvitationDelivery(builder.Configuration, builder.Environment.EnvironmentName,
            builder.Configuration[$"{OutboundProtectionOptions.SectionName}:{nameof(OutboundProtectionOptions.KeyDirectory)}"], builder.Configuration[ApiKeyDirectorySetting]);

        return builder;
    }
}
