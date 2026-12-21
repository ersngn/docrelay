using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.BuildingBlocks.Infrastructure.Validation;
using DocRelay.Workspaces.Application;
using DocRelay.Workspaces.Application.Bootstrap;
using DocRelay.Workspaces.Application.Directory;
using DocRelay.Workspaces.Application.Workspaces;
using DocRelay.Workspaces.Contracts;
using DocRelay.Workspaces.Infrastructure.Access;
using DocRelay.Workspaces.Infrastructure.Billing;
using DocRelay.Workspaces.Infrastructure.Bootstrap;
using DocRelay.Workspaces.Infrastructure.Directory;
using DocRelay.Workspaces.Infrastructure.Persistence;
using DocRelay.Workspaces.Infrastructure.Validation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Globalization;

namespace DocRelay.Workspaces.Infrastructure;

/// <summary>
/// Composition of the Workspaces module: the tenant context (registry, memberships, settings), the control-plane context
/// (directory and reservations, ADR-015 §5), the W01 use cases with their ports, and the <see cref="WorkspaceCreated"/>
/// event contract. Nothing connects at startup.
/// </summary>
public sealed class WorkspacesModule : IModule
{
    public string Name => "Workspaces";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDocRelayPersistence(configuration);
        services.AddTenantDbContext<WorkspacesDbContext>(WorkspacesDbContext.SchemaName);
        services.AddDocRelayControlPlane(configuration);
        services.AddControlPlaneDbContext<WorkspaceControlDbContext>(WorkspacesDbContext.SchemaName);

        services.AddSingleton(ReadBootstrapOptions(configuration.GetSection(WorkspaceBootstrapOptions.SectionName)));

        services.AddScoped<IMembershipDirectory, MembershipDirectory>();
        // Workspaces.Contracts ports for workspace-scoped modules (C01): the authorizer-side access read and the in-transaction
        // membership guard (RS-37).
        services.AddScoped<IWorkspaceAccessQuery, WorkspaceAccessQuery>();
        services.AddScoped<IWorkspaceMembershipGuard, WorkspaceMembershipGuard>();
        // B01 (design §5.3): the billing profile of the entered workspace, for Billing's trial provisioning only.
        services.AddScoped<IWorkspaceBillingProfileQuery, WorkspaceBillingProfileQuery>();
        services.AddScoped<ICreationReservationStore, CreationReservationStore>();
        services.AddScoped<IWorkspaceStore, WorkspaceStore>();
        services.AddScoped<IWorkspaceBootstrapLog, WorkspaceBootstrapLog>();
        services.AddScoped<WorkspaceBootstrapState>();
        services.AddIntegrationEvent<WorkspaceCreated>(WorkspaceCreated.Name, WorkspaceCreated.SchemaVersion);

        services.AddQueryHandler<ListWorkspacesQuery, BuildingBlocks.Application.Pagination.Page<DirectoryEntry>, ListWorkspacesHandler>();
        services.AddRequestAuthorizer<ListWorkspacesQuery, ListWorkspacesAuthorizer>();
        services.AddQueryHandler<GetWorkspaceQuery, WorkspaceDetails, GetWorkspaceHandler>();
        services.AddRequestAuthorizer<GetWorkspaceQuery, WorkspaceMemberAuthorizer>();
        services.AddCommandHandler<CreateWorkspaceCommand, CreatedWorkspace, CreateWorkspaceHandler>();
        services.AddRequestAuthorizer<CreateWorkspaceCommand, WorkspaceBootstrapAuthorizer>();
        services.AddRequestValidator<CreateWorkspaceCommand, CreateWorkspaceCommandValidator>();

        // W02 (design W02.md, ADR-023): UpdateWorkspace and UpdateWorkspaceSettings (workspace.manage: Owner, Admin; re-checked on
        // a locked membership row in the transaction), GetWorkspaceSettings (workspace.read).
        services.AddCommandHandler<UpdateWorkspaceCommand, WorkspaceDetails, UpdateWorkspaceHandler>();
        services.AddRequestAuthorizer<UpdateWorkspaceCommand, WorkspaceManagerAuthorizer>();
        services.AddRequestValidator<UpdateWorkspaceCommand, UpdateWorkspaceCommandValidator>();
        services.AddCommandHandler<UpdateWorkspaceSettingsCommand, SettingsDetails, UpdateWorkspaceSettingsHandler>();
        services.AddRequestAuthorizer<UpdateWorkspaceSettingsCommand, WorkspaceManagerAuthorizer>();
        services.AddRequestValidator<UpdateWorkspaceSettingsCommand, UpdateWorkspaceSettingsCommandValidator>();
        services.AddQueryHandler<GetWorkspaceSettingsQuery, SettingsDetails, GetWorkspaceSettingsHandler>();
        services.AddRequestAuthorizer<GetWorkspaceSettingsQuery, WorkspaceMemberAuthorizer>();

        // U01 (design §5.5, OD-U01-8, CR-U01-01): listActivity over the Audit read port (Audit.Contracts; the existing
        // Workspaces → Audit edge). Owner and Admin only until K01 (OD-U01-2).
        services.AddQueryHandler<Application.Activity.ListActivityQuery, BuildingBlocks.Application.Pagination.Page<Application.Activity.ActivityItem>,
            Application.Activity.ListActivityHandler>();
        services.AddRequestAuthorizer<Application.Activity.ListActivityQuery, WorkspaceManagerAuthorizer>();
        services.AddRequestValidator<Application.Activity.ListActivityQuery, ListActivityQueryValidator>();
    }

    /// <summary>Reads the bootstrap limits (absent values keep the approved defaults); invalid values fail at startup.</summary>
    internal static WorkspaceBootstrapOptions ReadBootstrapOptions(IConfigurationSection section)
    {
        var options = new WorkspaceBootstrapOptions();
        options.LeaseDuration = Duration(section, nameof(options.LeaseDuration), options.LeaseDuration);
        if (options.LeaseDuration < WorkspaceBootstrapOptions.MinimumLeaseDuration)
        {
            // The lease must cover the tenant plane's worst case (design §7.2); a shorter one only causes needless takeovers.
            throw new InvalidOperationException($"{section.Path}:{nameof(options.LeaseDuration)} must be at least {WorkspaceBootstrapOptions.MinimumLeaseDuration}.");
        }
        options.ReplayWindow = Duration(section, nameof(options.ReplayWindow), options.ReplayWindow);
        options.InProgressRetryAfter = Duration(section, nameof(options.InProgressRetryAfter), options.InProgressRetryAfter);
        if (section[nameof(options.MaxReservationsPerWindow)] is { } max)
        {
            options.MaxReservationsPerWindow = int.TryParse(max, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
                ? value
                : throw new InvalidOperationException($"{section.Path}:{nameof(options.MaxReservationsPerWindow)} must be a positive integer.");
        }

        return options;
    }

    private static TimeSpan Duration(IConfigurationSection section, string key, TimeSpan fallback) =>
        section[key] is not { } raw
            ? fallback
            : TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var value) && value > TimeSpan.Zero
                ? value
                : throw new InvalidOperationException($"{section.Path}:{key} must be a positive time span.");
}
