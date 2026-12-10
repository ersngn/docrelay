using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Contacts.Application.Contacts;
using DocRelay.Contacts.Domain.Contacts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DocRelay.Contacts.Infrastructure.Persistence;

/// <summary>
/// <see cref="IContactStore"/> on <see cref="ContactsDbContext"/> (<c>docrelay_app</c>, RLS <c>tenant_scope</c> plus the EF tenant
/// filter). The only writer of <c>search_key</c> (I-7, ARCH-04): it is derived from the display name in the same statement.
/// <list type="bullet">
/// <item>RS-38 <see cref="NowAsync"/>: <c>SELECT clock_timestamp()</c>.</item>
/// <item>RS-39 <see cref="FindForUpdateAsync"/>: the contact row under <c>FOR UPDATE</c> (third in the lock order).</item>
/// </list>
/// Only SQLSTATE 23505 on <c>uq_contacts_contacts_active_email</c> becomes <see cref="ContactWriteResult.DuplicateActiveEmail"/>
/// (I-5); it is caught outside the joined transaction (the failed statement aborts it, and the pipeline rolls it back), and
/// the change tracker is cleared. Every other database error propagates (500).
/// </summary>
internal sealed class ContactStore(ContactsDbContext db, IWorkspaceScope scope) : IContactStore
{
    private const string UniqueViolation = "23505";

    private Guid WorkspaceId => scope.WorkspaceId ?? throw new InvalidOperationException("Contacts are read and written only in an entered scope.");

    public Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(ct =>
            db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct), cancellationToken);

    public async Task<Contact?> FindForUpdateAsync(Guid contactId, CancellationToken cancellationToken)
    {
        var workspaceId = WorkspaceId;
        var rows = await db.ExecuteInTenantTransactionAsync(ct => db.Database.SqlQuery<LockedContact>($"""
                SELECT id AS "Id", workspace_id AS "WorkspaceId", type AS "Type", display_name AS "DisplayName", email AS "Email",
                       email_normalized AS "EmailNormalized", locale AS "Locale", external_ref AS "ExternalRef", archived_at AS "ArchivedAt",
                       version AS "Version", created_at AS "CreatedAt", updated_at AS "UpdatedAt"
                FROM contacts.contacts WHERE workspace_id = {workspaceId} AND id = {contactId} FOR UPDATE
                """).ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        return rows is [var row]
            ? Contact.FromPersisted(row.Id, row.WorkspaceId, row.Type, row.DisplayName, row.Email, row.EmailNormalized, row.Locale,
                row.ExternalRef, row.ArchivedAt, row.Version, row.CreatedAt, row.UpdatedAt)
            : null;
    }

    public async Task<Contact?> FindAsync(Guid contactId, CancellationToken cancellationToken)
    {
        var row = await db.ExecuteInTenantTransactionAsync(ct => db.Contacts.AsNoTracking()
            .Where(c => c.Id == contactId)
            .SingleOrDefaultAsync(ct), cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToContact(row);
    }

    public async Task<ContactWriteResult> InsertAsync(Contact contact, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contact);
        try
        {
            await db.ExecuteInTenantTransactionAsync(ct =>
            {
                db.Contacts.Add(new ContactRow
                {
                    Id = contact.Id,
                    WorkspaceId = contact.WorkspaceId,
                    Type = contact.Type,
                    DisplayName = contact.DisplayName,
                    SearchKey = SearchKeyOf(contact.DisplayName),
                    Email = contact.Email,
                    EmailNormalized = contact.EmailNormalized,
                    Locale = contact.Locale,
                    ExternalRef = contact.ExternalRef,
                    ArchivedAt = contact.ArchivedAt,
                    Version = contact.Version,
                    CreatedAt = contact.CreatedAt,
                    UpdatedAt = contact.UpdatedAt,
                });
                return Task.CompletedTask; // flushed by the transaction helper
            }, cancellationToken).ConfigureAwait(false);
            return ContactWriteResult.Written;
        }
        catch (Exception error) when (IsActiveEmailDuplicate(error))
        {
            // The failed statement aborted the joined transaction. The caller returns a failure result, which TransactionBehavior
            // turns into a rollback outcome; nothing may run on this transaction afterwards (code review n-2).
            db.ChangeTracker.Clear();
            return ContactWriteResult.DuplicateActiveEmail;
        }
    }

    public async Task<ContactWriteResult> UpdateAsync(Contact current, Contact next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(next);
        var searchKey = SearchKeyOf(next.DisplayName);
        try
        {
            var updated = await db.ExecuteInTenantTransactionAsync(ct => db.Contacts
                .Where(c => c.Id == current.Id && c.Version == current.Version)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Type, next.Type)
                    .SetProperty(c => c.DisplayName, next.DisplayName)
                    .SetProperty(c => c.SearchKey, searchKey)
                    .SetProperty(c => c.Email, next.Email)
                    .SetProperty(c => c.EmailNormalized, next.EmailNormalized)
                    .SetProperty(c => c.Locale, next.Locale)
                    .SetProperty(c => c.ExternalRef, next.ExternalRef)
                    .SetProperty(c => c.ArchivedAt, next.ArchivedAt)
                    .SetProperty(c => c.Version, next.Version)
                    .SetProperty(c => c.UpdatedAt, next.UpdatedAt), ct), cancellationToken).ConfigureAwait(false);
            return updated == 1 ? ContactWriteResult.Written : ContactWriteResult.Stale;
        }
        catch (Exception error) when (IsActiveEmailDuplicate(error))
        {
            db.ChangeTracker.Clear();
            return ContactWriteResult.DuplicateActiveEmail;
        }
    }

    public async Task<IReadOnlyList<Contact>> ListAsync(ContactListFilter filter, KeysetPosition? after, int take, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var query = db.Contacts.AsNoTracking();
        query = filter.Archived ? query.Where(static c => c.ArchivedAt != null) : query.Where(static c => c.ArchivedAt == null);
        if (filter.NameTerm is { } name && filter.EmailTerm is { } email)
        {
            query = query.Where(c => c.SearchKey.Contains(name) || c.EmailNormalized.Contains(email));
        }
        else if (filter.NameTerm is { } nameOnly)
        {
            query = query.Where(c => c.SearchKey.Contains(nameOnly));
        }
        else if (filter.EmailTerm is { } emailOnly)
        {
            query = query.Where(c => c.EmailNormalized.Contains(emailOnly));
        }

        if (after is { } position)
        {
            var (timestamp, id) = (position.Timestamp, position.Id);
            query = query.Where(c => c.UpdatedAt < timestamp || (c.UpdatedAt == timestamp && c.Id < id));
        }

        var rows = await db.ExecuteInTenantTransactionAsync(ct => query
            .OrderByDescending(static c => c.UpdatedAt).ThenByDescending(static c => c.Id)
            .Take(take)
            .ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        return rows.ConvertAll(ToContact);
    }

    /// <summary>The single derivation of <c>search_key</c> (I-7). A valid display name always fits (DOM-05).</summary>
    private static string SearchKeyOf(string displayName)
    {
        var key = ContactSearchKey.Fold(displayName);
        return ContactSearchKey.FitsColumn(key) ? key : throw new InvalidOperationException("The search key exceeds its proven bound.");
    }

    /// <summary>I-5: SQLSTATE 23505 on exactly the active-email index, anywhere in the exception chain (both shapes, m-2).</summary>
    internal static bool IsActiveEmailDuplicate(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: UniqueViolation } postgres)
            {
                return postgres.ConstraintName == ContactsDbContext.ActiveEmailUnique;
            }
        }

        return false;
    }

    private static Contact ToContact(ContactRow row) => Contact.FromPersisted(
        row.Id, row.WorkspaceId, row.Type, row.DisplayName, row.Email, row.EmailNormalized, row.Locale, row.ExternalRef, row.ArchivedAt,
        row.Version, row.CreatedAt, row.UpdatedAt);

    private sealed record LockedContact(
        Guid Id, Guid WorkspaceId, string Type, string DisplayName, string Email, string EmailNormalized, string Locale, string? ExternalRef,
        DateTimeOffset? ArchivedAt, long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
    {
        public override string ToString() => $"{nameof(LockedContact)} {{ {Id} }}";
    }
}
