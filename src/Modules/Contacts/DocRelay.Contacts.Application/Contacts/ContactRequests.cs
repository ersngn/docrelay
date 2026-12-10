using DocRelay.BuildingBlocks.Application.Concurrency;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.Contacts.Domain.Contacts;

namespace DocRelay.Contacts.Application.Contacts;

/// <summary>The <c>ContactCreate</c> values as received (validated by the request validator, normalized by the handler).</summary>
public sealed record ContactInput(string? Type, string? DisplayName, string? Email, string? Locale, string? ExternalRef)
{
    public override string ToString() => $"{nameof(ContactInput)} {{ redacted }}";
}

/// <summary>
/// The <c>ContactUpdate</c> values as received. A null member was omitted (the HTTP edge rejects an explicit null for these);
/// <see cref="ExternalRef"/> is three-state (CR-C01-01): omitted (<see cref="ExternalRefPresent"/> false), a string, or an
/// explicit null that clears it.
/// </summary>
public sealed record ContactPatchInput(string? Type, string? DisplayName, string? Email, string? Locale, bool ExternalRefPresent, string? ExternalRef)
{
    public bool IsEmpty => Type is null && DisplayName is null && Email is null && Locale is null && !ExternalRefPresent;

    public override string ToString() => $"{nameof(ContactPatchInput)} {{ redacted }}";
}

/// <summary>CreateContact (BUS-09, <c>contacts.write</c>): idempotent (Idempotency-Key); the route id is a selector only.</summary>
public sealed record CreateContactCommand(Guid WorkspaceId, ContactInput Input, IdempotencyRequest Idempotency)
    : ICommand<ContactDetails>, IIdempotentCommand
{
    public override string ToString() => $"{nameof(CreateContactCommand)} {{ redacted }}"; // no idempotency key or input
}

/// <summary>UpdateContact (PATCH, <c>contacts.write</c>): If-Match required; not idempotent by key (contract).</summary>
public sealed record UpdateContactCommand(Guid WorkspaceId, Guid ContactId, Precondition IfMatch, ContactPatchInput Input) : ICommand<ContactDetails>
{
    public override string ToString() => $"{nameof(UpdateContactCommand)} {{ redacted }}"; // no idempotency key or input
}

/// <summary>ArchiveContact (<c>contacts.write</c>): If-Match and Idempotency-Key required.</summary>
public sealed record ArchiveContactCommand(Guid WorkspaceId, Guid ContactId, Precondition IfMatch, IdempotencyRequest Idempotency)
    : ICommand<ContactDetails>, IIdempotentCommand
{
    public override string ToString() => $"{nameof(ArchiveContactCommand)} {{ redacted }}"; // no idempotency key or input
}

/// <summary>RestoreContact (<c>contacts.write</c>): If-Match and Idempotency-Key required.</summary>
public sealed record RestoreContactCommand(Guid WorkspaceId, Guid ContactId, Precondition IfMatch, IdempotencyRequest Idempotency)
    : ICommand<ContactDetails>, IIdempotentCommand
{
    public override string ToString() => $"{nameof(RestoreContactCommand)} {{ redacted }}"; // no idempotency key or input
}

/// <summary>GetContact (<c>contacts.read</c>).</summary>
public sealed record GetContactQuery(Guid WorkspaceId, Guid ContactId) : IQuery<ContactDetails>;

/// <summary>
/// ListContacts (<c>contacts.read</c>). Raw query values: <see cref="Search"/> 1–160 characters when present (omitted applies
/// no search predicate), <see cref="Archived"/> <c>true</c>/<c>false</c> (omitted: active only), <see cref="GroupId"/> a UUID
/// (404 until C02, D09).
/// </summary>
public sealed record ListContactsQuery(Guid WorkspaceId, PageRequest Page, string? Search, string? Archived, string? GroupId) : IQuery<Page<ContactDetails>>
{
    public override string ToString() => $"{nameof(ListContactsQuery)} {{ redacted }}";
}

/// <summary>Representation identity of a contact (API guide §3): strong ETag over id, business audience, "v1" and version.</summary>
public static class ContactTags
{
    public const string ResourceType = "contact";

    public static string For(Contact contact)
    {
        ArgumentNullException.ThrowIfNull(contact);
        return EntityTag.For(ResourceType, contact.Id, ActorAudience.Business, "v1", contact.Version);
    }
}

/// <summary>The representation a handler returns (mapped to <c>ContactView</c> at the edge); never the search key.</summary>
public sealed record ContactDetails(
    Guid Id, string Type, string DisplayName, string Email, string Locale, string? ExternalRef, bool Archived, long Version,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string EntityTag)
{
    public static ContactDetails From(Contact contact)
    {
        ArgumentNullException.ThrowIfNull(contact);
        return new ContactDetails(contact.Id, contact.Type, contact.DisplayName, contact.Email, contact.Locale, contact.ExternalRef,
            contact.IsArchived, contact.Version, contact.CreatedAt, contact.UpdatedAt, ContactTags.For(contact));
    }

    public override string ToString() => $"{nameof(ContactDetails)} {{ {Id} }}";
}
