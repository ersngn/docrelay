using DocRelay.Audit.Contracts;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.Contacts.Domain.Contacts;
using DocRelay.Workspaces.Contracts;

namespace DocRelay.Contacts.Application.Contacts;

/// <summary>
/// The shared write path of the four C01 mutations (design §5.4). The pipeline has already authorized the caller, validated the
/// request, opened the tenant unit of work and (Create, Archive, Restore) reserved the idempotency key. Order inside the
/// transaction: membership guard (RS-37, <c>FOR SHARE</c>) → contact row lock (RS-39, <c>FOR UPDATE</c>) → If-Match, state rule,
/// no-op → database clock (RS-38) → conditional write → audit intent. A failure result rolls everything back (TransactionBehavior);
/// an exception (including 40P01) rolls back and becomes 500 without retry (owner decision 2).
/// </summary>
public sealed class ContactWriter(IWorkspaceMembershipGuard guard, IContactStore store, IOutbox outbox, ICurrentActor actor, IWorkspaceScope scope)
{
    public const string CreatedAction = "contact.created";
    public const string UpdatedAction = "contact.updated";
    public const string ArchivedAction = "contact.archived";
    public const string RestoredAction = "contact.restored";

    /// <summary>The in-transaction re-check every mutation and replay runs first (I-9, ARCH-02).</summary>
    public async Task<Error?> GuardAsync(CancellationToken cancellationToken) =>
        await guard.RevalidateWriteAsync(cancellationToken).ConfigureAwait(false) switch
        {
            MembershipGuardResult.Allowed => null,
            MembershipGuardResult.Forbidden => Error.Forbidden,
            _ => Error.NotFound,
        };

    public Guid WorkspaceId => scope.WorkspaceId ?? throw new InvalidOperationException("Contacts run only in an entered workspace scope.");

    public IContactStore Store => store;

    /// <summary>The <see cref="AuditRequested"/> intent of an effective mutation, in the same transaction (I-10). Ids only.</summary>
    public async Task AuditAsync(string action, Contact contact, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contact);
        var userId = Guid.TryParse(actor.SubjectId, out var id) && id != Guid.Empty
            ? id
            : throw new InvalidOperationException("Contact mutations are made by business users only.");
        await outbox.EnqueueAsync(
            new AuditRequested(action, contact.WorkspaceId, userId, ContactTags.ResourceType, contact.Id, contact.UpdatedAt),
            new IntegrationEventMetadata(contact.Id, contact.Version, Guid.CreateVersion7()),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Update, Archive and Restore after the guard: lock the row, check If-Match, decide, then clock and conditional write.
    /// </summary>
    public async Task<Result<ContactDetails>> ChangeAsync(
        Guid contactId, BuildingBlocks.Application.Concurrency.Precondition ifMatch, Func<Contact, ContactDecision> decide, string action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ifMatch);
        ArgumentNullException.ThrowIfNull(decide);
        var current = await store.FindForUpdateAsync(contactId, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return Error.NotFound;
        }

        if (!ifMatch.Matches(ContactTags.For(current)))
        {
            return Error.VersionMismatch;
        }

        var decision = decide(current);
        switch (decision.Kind)
        {
            case ContactDecisionKind.StateConflict:
                return new Error(ErrorCodes.StateConflict);
            case ContactDecisionKind.NoChange:
                return ContactDetails.From(current); // no clock read, no write, no audit (I-8, I-10)
        }

        var now = await store.NowAsync(cancellationToken).ConfigureAwait(false);
        var next = decision.Apply(now);
        switch (await store.UpdateAsync(current, next, cancellationToken).ConfigureAwait(false))
        {
            case ContactWriteResult.DuplicateActiveEmail:
                return new Error(ErrorCodes.DuplicateContact);
            case ContactWriteResult.Stale:
                return Error.VersionMismatch; // unreachable while the row is locked; never overwrites
        }

        await AuditAsync(action, next, cancellationToken).ConfigureAwait(false);
        return ContactDetails.From(next);
    }

    /// <summary>A protected replay (design §5.5): guard first, then the receipt's resource in its current state.</summary>
    public async Task<Result<ContactDetails>> ReplayAsync(IdempotencyReceipt receipt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (await GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        return receipt.ResourceId is { } id && await store.FindAsync(id, cancellationToken).ConfigureAwait(false) is { } current
            ? ContactDetails.From(current)
            : Error.NotFound;
    }
}

/// <summary>CreateContact: guard → clock (RS-38) → insert (unique-index wait possible) → audit. Receipt: id and 201.</summary>
public sealed class CreateContactHandler(ContactWriter writer)
    : ICommandHandler<CreateContactCommand, ContactDetails>, IIdempotentHandler<CreateContactCommand, ContactDetails>
{
    public async Task<Result<ContactDetails>> HandleAsync(CreateContactCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        var input = ContactInputs.ForCreate(command.Input);
        var now = await writer.Store.NowAsync(cancellationToken).ConfigureAwait(false);
        var contact = Contact.Create(
            Guid.CreateVersion7(), writer.WorkspaceId, input.Type, input.DisplayName, input.Email, input.Locale, input.ExternalRef, now);
        if (await writer.Store.InsertAsync(contact, cancellationToken).ConfigureAwait(false) == ContactWriteResult.DuplicateActiveEmail)
        {
            return new Error(ErrorCodes.DuplicateContact);
        }

        await writer.AuditAsync(ContactWriter.CreatedAction, contact, cancellationToken).ConfigureAwait(false);
        return ContactDetails.From(contact);
    }

    public IdempotencyReceipt CreateReceipt(ContactDetails result) => new(result?.Id, 201);

    public Task<Result<ContactDetails>> ReplayAsync(CreateContactCommand command, IdempotencyReceipt receipt, CancellationToken cancellationToken) =>
        writer.ReplayAsync(receipt, cancellationToken);
}

public sealed class UpdateContactHandler(ContactWriter writer) : ICommandHandler<UpdateContactCommand, ContactDetails>
{
    public async Task<Result<ContactDetails>> HandleAsync(UpdateContactCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        var changes = ContactInputs.ForUpdate(command.Input);
        return await writer.ChangeAsync(command.ContactId, command.IfMatch, current => ContactLifecycle.Update(current, changes),
            ContactWriter.UpdatedAction, cancellationToken).ConfigureAwait(false);
    }
}

public sealed class ArchiveContactHandler(ContactWriter writer)
    : ICommandHandler<ArchiveContactCommand, ContactDetails>, IIdempotentHandler<ArchiveContactCommand, ContactDetails>
{
    public async Task<Result<ContactDetails>> HandleAsync(ArchiveContactCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        return await writer.ChangeAsync(command.ContactId, command.IfMatch, ContactLifecycle.Archive, ContactWriter.ArchivedAction, cancellationToken)
            .ConfigureAwait(false);
    }

    public IdempotencyReceipt CreateReceipt(ContactDetails result) => new(result?.Id, 200);

    public Task<Result<ContactDetails>> ReplayAsync(ArchiveContactCommand command, IdempotencyReceipt receipt, CancellationToken cancellationToken) =>
        writer.ReplayAsync(receipt, cancellationToken);
}

public sealed class RestoreContactHandler(ContactWriter writer)
    : ICommandHandler<RestoreContactCommand, ContactDetails>, IIdempotentHandler<RestoreContactCommand, ContactDetails>
{
    public async Task<Result<ContactDetails>> HandleAsync(RestoreContactCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await writer.GuardAsync(cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        return await writer.ChangeAsync(command.ContactId, command.IfMatch, ContactLifecycle.Restore, ContactWriter.RestoredAction, cancellationToken)
            .ConfigureAwait(false);
    }

    public IdempotencyReceipt CreateReceipt(ContactDetails result) => new(result?.Id, 200);

    public Task<Result<ContactDetails>> ReplayAsync(RestoreContactCommand command, IdempotencyReceipt receipt, CancellationToken cancellationToken) =>
        writer.ReplayAsync(receipt, cancellationToken);
}

/// <summary>GetContact: one read in the entered scope (authorized by the pipeline only; design §5.3, convention n-3).</summary>
public sealed class GetContactHandler(IContactStore store) : IQueryHandler<GetContactQuery, ContactDetails>
{
    public async Task<Result<ContactDetails>> HandleAsync(GetContactQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return await store.FindAsync(query.ContactId, cancellationToken).ConfigureAwait(false) is { } contact
            ? ContactDetails.From(contact)
            : Error.NotFound;
    }
}

/// <summary>
/// ListContacts (design §5.6): keyset paging over <c>updated_at DESC, id DESC</c> with a cursor bound to the scope, the actor,
/// the list, the digest of every effective predicate and the sort. Not snapshot-consistent (owner decision 4).
/// </summary>
public sealed class ListContactsHandler(IContactStore store, ICursorProtector cursors, IWorkspaceScope scope, ICurrentActor actor)
    : IQueryHandler<ListContactsQuery, Page<ContactDetails>>
{
    public async Task<Result<Page<ContactDetails>>> HandleAsync(ListContactsQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        _ = ContactSearch.TryGroupId(query.GroupId, out var groupId);
        var filter = ContactSearch.Filter(query);
        var binding = CursorBinding.ForCurrent(scope, actor, ContactSearch.ListName, ContactSearch.Digest(filter, groupId), ContactSearch.Sort);

        KeysetPosition? after = null;
        if (query.Page.Cursor is { } cursor)
        {
            if (!cursors.TryUnprotect(cursor, binding, out var position))
            {
                return Error.InvalidCursor;
            }

            after = position;
        }

        if (groupId is not null)
        {
            return Error.NotFound; // D09: no group can exist before C02; never ignored, never a cross-workspace oracle
        }

        var rows = await store.ListAsync(filter, after, query.Page.Limit + 1, cancellationToken).ConfigureAwait(false);
        var items = rows.Take(query.Page.Limit).ToList();
        var next = rows.Count > query.Page.Limit
            ? cursors.Protect(binding, new KeysetPosition(items[^1].UpdatedAt, items[^1].Id))
            : null;
        return new Page<ContactDetails>(items.ConvertAll(ContactDetails.From), next);
    }
}

/// <summary>Normalizes validated input with the domain rules (the request validator ran them first).</summary>
internal static class ContactInputs
{
    public sealed record Create(string Type, string DisplayName, EmailAddress Email, string Locale, string? ExternalRef)
    {
        public override string ToString() => $"{nameof(Create)} {{ redacted }}"; // security review N-5
    }

    public static Create ForCreate(ContactInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        Ensure(ContactRules.CheckDisplayName(input.DisplayName, out var name));
        Ensure(ContactRules.CheckEmail(input.Email, out var email));
        string? externalRef = null;
        if (input.ExternalRef is not null)
        {
            Ensure(ContactRules.CheckExternalRef(input.ExternalRef, out var normalized));
            externalRef = normalized;
        }

        return ContactRules.IsType(input.Type) && ContactRules.IsLocale(input.Locale)
            ? new Create(input.Type!, name, email, input.Locale!, externalRef)
            : throw new InvalidOperationException("The contact input was not validated.");
    }

    public static ContactChanges ForUpdate(ContactPatchInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        string? name = null;
        if (input.DisplayName is not null)
        {
            Ensure(ContactRules.CheckDisplayName(input.DisplayName, out var normalized));
            name = normalized;
        }

        EmailAddress? email = null;
        if (input.Email is not null)
        {
            Ensure(ContactRules.CheckEmail(input.Email, out var address));
            email = address;
        }

        Optional<string?> externalRef = default;
        if (input.ExternalRefPresent)
        {
            string? cleared = null;
            if (input.ExternalRef is { } value)
            {
                Ensure(ContactRules.CheckExternalRef(value, out var normalized));
                cleared = normalized;
            }

            externalRef = Optional.Of(cleared);
        }

        if ((input.Type is not null && !ContactRules.IsType(input.Type)) || (input.Locale is not null && !ContactRules.IsLocale(input.Locale)))
        {
            throw new InvalidOperationException("The contact input was not validated.");
        }

        return new ContactChanges { Type = input.Type, DisplayName = name, Email = email, Locale = input.Locale, ExternalRef = externalRef };
    }

    private static void Ensure(ContactFieldProblem problem)
    {
        if (problem != ContactFieldProblem.None)
        {
            throw new InvalidOperationException("The contact input was not validated.");
        }
    }
}
