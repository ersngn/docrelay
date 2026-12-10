using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.Contacts.Domain.Contacts;

namespace DocRelay.Contacts.Application.Contacts;

public enum ContactWriteResult
{
    Written,

    /// <summary>SQLSTATE 23505 on <c>uq_contacts_contacts_active_email</c> only (I-5): 409 <c>DUPLICATE_CONTACT</c>.</summary>
    DuplicateActiveEmail,

    /// <summary>The conditional update matched no row (version changed): 412.</summary>
    Stale,
}

/// <summary>The effective list predicates (design §5.6), computed once and bound into the cursor digest.</summary>
public sealed record ContactListFilter(bool Archived, string? NameTerm, string? EmailTerm)
{
    public override string ToString() => $"{nameof(ContactListFilter)} {{ redacted }}";
}

/// <summary>
/// Contacts persistence (Contacts.Infrastructure). Every method runs in the scope's tenant transaction (joining the operation's
/// unit of work when one is active) for the entered workspace only. Raw SQL: RS-38 (<see cref="NowAsync"/>) and RS-39
/// (<see cref="FindForUpdateAsync"/>).
/// </summary>
public interface IContactStore
{
    /// <summary>RS-38: <c>clock_timestamp()</c>, the database time authority (I-8).</summary>
    Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken);

    /// <summary>RS-39: the contact row under <c>FOR UPDATE</c>, or null when it is not in the scoped workspace.</summary>
    Task<Contact?> FindForUpdateAsync(Guid contactId, CancellationToken cancellationToken);

    Task<Contact?> FindAsync(Guid contactId, CancellationToken cancellationToken);

    Task<ContactWriteResult> InsertAsync(Contact contact, CancellationToken cancellationToken);

    /// <summary>The conditional update <c>WHERE id = … AND version = current.Version</c> to <paramref name="next"/>.</summary>
    Task<ContactWriteResult> UpdateAsync(Contact current, Contact next, CancellationToken cancellationToken);

    /// <summary>Keyset page ordered by <c>updated_at DESC, id DESC</c>, strictly after <paramref name="after"/>.</summary>
    Task<IReadOnlyList<Contact>> ListAsync(ContactListFilter filter, KeysetPosition? after, int take, CancellationToken cancellationToken);
}
