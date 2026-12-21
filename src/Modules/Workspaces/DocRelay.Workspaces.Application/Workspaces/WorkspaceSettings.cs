using DocRelay.Audit.Contracts;
using DocRelay.BuildingBlocks.Application.Concurrency;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.Workspaces.Contracts;
using DocRelay.Workspaces.Domain.Workspaces;

namespace DocRelay.Workspaces.Application.Workspaces;

/// <summary>The <c>WorkspaceUpdate</c> values as received; null = omitted (the HTTP edge rejects an explicit null).</summary>
public sealed record WorkspacePatchInput(string? Name, string? Locale, string? TimeZone)
{
    public override string ToString() => $"{nameof(WorkspacePatchInput)} {{ redacted }}";
}

/// <summary>UpdateWorkspace (PATCH, <c>workspace.manage</c>): If-Match required; not idempotent by key (contract).</summary>
public sealed record UpdateWorkspaceCommand(Guid WorkspaceId, Precondition IfMatch, WorkspacePatchInput Input) : ICommand<WorkspaceDetails>
{
    public override string ToString() => $"{nameof(UpdateWorkspaceCommand)} {{ redacted }}"; // no name or other input
}

/// <summary>
/// The <c>SettingsUpdate</c> values as received. <see cref="DefaultAccessPolicy"/> null = omitted; the reminder default is
/// three-state: omitted (<see cref="DefaultReminderPolicyPresent"/> false), an id, or an explicit null.
/// </summary>
public sealed record SettingsPatchInput(string? DefaultAccessPolicy, bool DefaultReminderPolicyPresent, Guid? DefaultReminderPolicyId)
{
    public override string ToString() => $"{nameof(SettingsPatchInput)} {{ redacted }}";
}

/// <summary>UpdateWorkspaceSettings (PATCH, <c>workspace.manage</c>): If-Match required.</summary>
public sealed record UpdateWorkspaceSettingsCommand(Guid WorkspaceId, Precondition IfMatch, SettingsPatchInput Input) : ICommand<SettingsDetails>
{
    public override string ToString() => $"{nameof(UpdateWorkspaceSettingsCommand)} {{ redacted }}";
}

/// <summary>GetWorkspaceSettings (<c>workspace.read</c>, BUS-17).</summary>
public sealed record GetWorkspaceSettingsQuery(Guid WorkspaceId) : IQuery<SettingsDetails>;

/// <summary>
/// Representation identities (API guide §3, ADR-023). The workspace view carries the caller's role, so its tag binds the
/// caller's membership id and version as well as the registry version (OD-W02-6: two members at equal versions never share a
/// tag); a tag issued before W02 never matches again (412). The settings view is the same for every reader.
/// </summary>
public static class WorkspaceTags
{
    public const string WorkspaceType = "workspace";
    public const string SettingsType = "workspace_settings";

    public static string For(WorkspaceDetails workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return ForWorkspace(workspace.Id, workspace.Version, workspace.MembershipId, workspace.MembershipVersion);
    }

    public static string ForWorkspace(Guid workspaceId, long registryVersion, Guid membershipId, long membershipVersion) =>
        EntityTag.For(WorkspaceType, workspaceId, ActorAudience.Business,
            $"m:{membershipId:D}:{membershipVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)}", registryVersion);

    public static string For(SettingsDetails settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return EntityTag.For(SettingsType, settings.Id, ActorAudience.Business, "v1", settings.Version);
    }
}

/// <summary>
/// The <c>workspace.manage</c> authorizer (Owner, Admin; permission matrix), before any lock: the caller's current membership,
/// read through the reviewed <see cref="IWorkspaceAccessQuery"/> (control-plane directory, verified business user), must be
/// active in an active workspace (else 404, existence never leaks) and its role Owner or Admin (else 403). The handlers
/// re-check on a locked membership row inside the transaction (§5.2).
/// </summary>
public sealed class WorkspaceManagerAuthorizer(IWorkspaceAccessQuery access)
    : IRequestAuthorizer<UpdateWorkspaceCommand>, IRequestAuthorizer<UpdateWorkspaceSettingsCommand>,
      IRequestAuthorizer<Activity.ListActivityQuery>
{
    /// <summary>
    /// <c>listActivity</c> (U01 design §5.5, OD-U01-2): Owner and Admin read all of their workspace's activity; Member and Viewer stay
    /// default-denied (403) until K01 defines their resource-scoped read; anyone else gets the same 404.
    /// </summary>
    public Task<AuthorizationDecision> AuthorizeAsync(Activity.ListActivityQuery request, ICurrentActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return DecideAsync(request.WorkspaceId, actor, cancellationToken);
    }

    public Task<AuthorizationDecision> AuthorizeAsync(UpdateWorkspaceCommand request, ICurrentActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return DecideAsync(request.WorkspaceId, actor, cancellationToken);
    }

    public Task<AuthorizationDecision> AuthorizeAsync(UpdateWorkspaceSettingsCommand request, ICurrentActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return DecideAsync(request.WorkspaceId, actor, cancellationToken);
    }

    private async Task<AuthorizationDecision> DecideAsync(Guid workspaceId, ICurrentActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (WorkspaceActor.BusinessUserId(actor) is null)
        {
            return AuthorizationDecision.Deny(Error.Forbidden);
        }

        if (workspaceId == Guid.Empty
            || await access.FindForCurrentUserAsync(workspaceId, cancellationToken).ConfigureAwait(false) is not { IsActiveMemberOfActiveWorkspace: true } membership)
        {
            return AuthorizationDecision.Deny(Error.NotFound);
        }

        return WorkspaceWireValues.MayManage(membership.Role)
            ? AuthorizationDecision.AllowWorkspace(workspaceId)
            : AuthorizationDecision.Deny(Error.Forbidden);
    }
}

/// <summary>
/// UpdateWorkspace (design W02 §2, §5.2, §5.3). Inside the tenant unit of work: registry <c>FOR NO KEY UPDATE</c> (RS-47) →
/// caller's membership <c>FOR SHARE</c> (RS-48) → 404 (gone or not active) / 403 (no longer Owner or Admin) → 412 (tag from the
/// locked rows) → no-op (200, same tag, no audit) → clock (RS-50) → conditional update → audit intent (ids only). A failure
/// result rolls everything back; an exception (40P01, cancellation, a fault) rolls back and becomes 500 without retry.
/// </summary>
public sealed class UpdateWorkspaceHandler(IWorkspaceStore store, IOutbox outbox, ICurrentActor actor)
    : ICommandHandler<UpdateWorkspaceCommand, WorkspaceDetails>
{
    public const string UpdatedAction = "workspace.updated";

    public async Task<Result<WorkspaceDetails>> HandleAsync(UpdateWorkspaceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var userId = WorkspaceActor.BusinessUserId(actor) ?? throw new InvalidOperationException("The authorizer admits business users only.");
        var registry = await store.LockRegistryAsync(command.WorkspaceId, cancellationToken).ConfigureAwait(false);
        var membership = await store.LockMembershipAsync(command.WorkspaceId, userId, cancellationToken).ConfigureAwait(false);
        if (registry is not { Status: WorkspaceWireValues.Active } || membership is not { Status: WorkspaceWireValues.Active })
        {
            return Error.NotFound;
        }

        if (!WorkspaceWireValues.MayManage(membership.Role))
        {
            return Error.Forbidden;
        }

        var current = Details(registry, membership, registry.Name, registry.Locale, registry.TimeZone, registry.Version);
        if (!command.IfMatch.Matches(WorkspaceTags.For(current)))
        {
            return Error.VersionMismatch;
        }

        var input = command.Input;
        var name = registry.Name;
        if (input.Name is not null)
        {
            // The validator has accepted the value; the stored form is its normalization (NFC, trimmed).
            _ = WorkspaceRules.CheckName(input.Name, out name);
        }

        var locale = input.Locale ?? registry.Locale;
        var timeZone = input.TimeZone ?? registry.TimeZone;
        if (name == registry.Name && locale == registry.Locale && timeZone == registry.TimeZone)
        {
            return current; // no clock read, no write, no audit (C01 D10)
        }

        var now = await store.NowAsync(cancellationToken).ConfigureAwait(false);
        if (!await store.UpdateRegistryAsync(registry.Id, registry.Version, name, locale, timeZone, now, cancellationToken).ConfigureAwait(false))
        {
            return Error.VersionMismatch; // unreachable while the row is locked; never overwrites
        }

        var next = Details(registry, membership, name, locale, timeZone, registry.Version + 1);
        await outbox.EnqueueAsync(
            new AuditRequested(UpdatedAction, registry.Id, userId, WorkspaceTags.WorkspaceType, registry.Id, now),
            new IntegrationEventMetadata(registry.Id, next.Version, Guid.CreateVersion7()),
            cancellationToken).ConfigureAwait(false);
        return next;
    }

    private static WorkspaceDetails Details(LockedRegistry registry, LockedMembership membership, string name, string locale, string timeZone, long version) =>
        new(registry.Id, name, registry.Status, membership.Role, membership.Status, locale, timeZone, registry.BillingCountry,
            registry.Currency, version, membership.Id, membership.Version);
}

/// <summary>
/// UpdateWorkspaceSettings (design W02 §2, §5.2, §5.3). The reminder default accepts only null until N02 (OD-W02-2: 422
/// <c>INVALID</c> before any lock; the same answer for every id, so nothing about any workspace is revealed). Inside the
/// tenant unit of work: caller's membership <c>FOR SHARE</c> (RS-48, the membership row only) and the registry status as a
/// plain read (never locked, so a settings write never waits behind a registry lock) → 404 / 403 → settings
/// <c>FOR NO KEY UPDATE</c> (RS-49) → 412 → no-op → clock → conditional update → audit intent. A missing settings row is an
/// integrity fault (500, nothing written).
/// </summary>
public sealed class UpdateWorkspaceSettingsHandler(IWorkspaceStore store, IOutbox outbox, ICurrentActor actor)
    : ICommandHandler<UpdateWorkspaceSettingsCommand, SettingsDetails>
{
    public const string UpdatedAction = "workspace.settings_updated";

    public static Error ReminderPolicyUnavailable { get; } =
        new(ErrorCodes.DomainValidationFailed, [new FieldError("defaultReminderPolicyId", FieldErrorCodes.Invalid)]);

    public async Task<Result<SettingsDetails>> HandleAsync(UpdateWorkspaceSettingsCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var userId = WorkspaceActor.BusinessUserId(actor) ?? throw new InvalidOperationException("The authorizer admits business users only.");
        var input = command.Input;
        if (input.DefaultReminderPolicyPresent && input.DefaultReminderPolicyId is not null)
        {
            return ReminderPolicyUnavailable; // no reminder policy can exist before N02 (OD-W02-2)
        }

        var membership = await store.LockMembershipAsync(command.WorkspaceId, userId, cancellationToken).ConfigureAwait(false);
        if (membership is not { Status: WorkspaceWireValues.Active }
            || await store.ReadStatusAsync(command.WorkspaceId, cancellationToken).ConfigureAwait(false) != WorkspaceWireValues.Active)
        {
            return Error.NotFound;
        }

        if (!WorkspaceWireValues.MayManage(membership.Role))
        {
            return Error.Forbidden;
        }

        var settings = await store.LockSettingsAsync(command.WorkspaceId, cancellationToken).ConfigureAwait(false)
            ?? throw WorkspaceSettingsFault.Missing();
        if (!command.IfMatch.Matches(WorkspaceTags.For(settings)))
        {
            return Error.VersionMismatch;
        }

        var policy = input.DefaultAccessPolicy ?? settings.DefaultAccessPolicy;
        var reminder = input.DefaultReminderPolicyPresent ? input.DefaultReminderPolicyId : settings.DefaultReminderPolicyId;
        if (policy == settings.DefaultAccessPolicy && reminder == settings.DefaultReminderPolicyId)
        {
            return settings; // no-op (C01 D10)
        }

        var now = await store.NowAsync(cancellationToken).ConfigureAwait(false);
        if (!await store.UpdateSettingsAsync(settings.Id, settings.Version, policy, reminder, now, cancellationToken).ConfigureAwait(false))
        {
            return Error.VersionMismatch; // unreachable while the row is locked
        }

        var next = settings with { DefaultAccessPolicy = policy, DefaultReminderPolicyId = reminder, Version = settings.Version + 1 };
        await outbox.EnqueueAsync(
            new AuditRequested(UpdatedAction, settings.WorkspaceId, userId, WorkspaceTags.SettingsType, settings.Id, now),
            new IntegrationEventMetadata(settings.Id, next.Version, Guid.CreateVersion7()),
            cancellationToken).ConfigureAwait(false);
        return next;
    }
}

/// <summary>
/// GetWorkspaceSettings: the caller's membership re-checked in the entered scope (plain read; W01 D1 pattern: a removal
/// committed before this read is 404) and the workspace active; then the settings row. A missing row is an integrity fault.
/// </summary>
public sealed class GetWorkspaceSettingsHandler(IWorkspaceStore store, ICurrentActor actor) : IQueryHandler<GetWorkspaceSettingsQuery, SettingsDetails>
{
    public async Task<Result<SettingsDetails>> HandleAsync(GetWorkspaceSettingsQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var userId = WorkspaceActor.BusinessUserId(actor) ?? throw new InvalidOperationException("The authorizer admits business users only.");
        var details = await store.ReadAsync(query.WorkspaceId, userId, cancellationToken).ConfigureAwait(false);
        if (details is not { MembershipStatus: WorkspaceWireValues.Active, Status: WorkspaceWireValues.Active })
        {
            return Error.NotFound;
        }

        return await store.ReadSettingsAsync(query.WorkspaceId, cancellationToken).ConfigureAwait(false) ?? throw WorkspaceSettingsFault.Missing();
    }
}

/// <summary>A registry row without its settings row (W01 writes both atomically): an integrity fault, never a 404 or a default.</summary>
public static class WorkspaceSettingsFault
{
    public static InvalidOperationException Missing() =>
        new("Workspace integrity fault: the settings row of the entered workspace is missing.");
}
