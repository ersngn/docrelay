using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.Contacts.Domain.Contacts;

namespace DocRelay.Contacts.Application.Contacts;

/// <summary>
/// The list filter semantics (design §5.6; owner decisions 4 and 5). The display-name term is the S2 fold of the trimmed search;
/// the email term is computed separately (D01: invariant ASCII lowercase) and only when the trimmed search is printable ASCII.
/// Neither raw value leaves this type: the cursor binds a SHA-256 digest of the effective predicates.
/// </summary>
public static class ContactSearch
{
    public const string ListName = "contacts";
    public const string Sort = "updated_at:desc,id:desc";
    public const int SearchMaxCodePoints = 160;

    public enum SearchProblem
    {
        None,
        Required,
        TooLong,
        NoTerm,
        Invalid,
    }

    /// <summary>Validates a present <c>search</c> value: empty or whitespace-only → Required; a value with no effective term → NoTerm.</summary>
    public static SearchProblem Check(string search)
    {
        ArgumentNullException.ThrowIfNull(search);
        var trimmed = search.Trim();
        if (trimmed.Length == 0)
        {
            return SearchProblem.Required;
        }

        if (ContactRules.HasControl(trimmed))
        {
            return SearchProblem.Invalid; // NUL would be a 500 in PostgreSQL; no control character can match a name
        }

        if (trimmed.EnumerateRunes().Count() > SearchMaxCodePoints)
        {
            return SearchProblem.TooLong;
        }

        var (name, email) = Terms(trimmed);
        return name is null && email is null ? SearchProblem.NoTerm : SearchProblem.None;
    }

    public static bool TryArchived(string? raw, out bool archived)
    {
        archived = raw == "true";
        return raw is null or "true" or "false";
    }

    public static bool TryGroupId(string? raw, out Guid? groupId)
    {
        groupId = null;
        if (raw is null)
        {
            return true;
        }

        if (Guid.TryParseExact(raw, "D", out var parsed))
        {
            groupId = parsed;
            return true;
        }

        return false;
    }

    /// <summary>The effective filter of a validated query.</summary>
    public static ContactListFilter Filter(ListContactsQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        _ = TryArchived(query.Archived, out var archived);
        var (name, email) = query.Search is null ? (null, null) : Terms(query.Search.Trim());
        return new ContactListFilter(archived, name, email);
    }

    /// <summary>The digest of every effective predicate (D08): name term, email term, archived and group.</summary>
    public static string Digest(ContactListFilter filter, Guid? groupId)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return FilterDigest.Compute(
        [
            new("archived", filter.Archived ? "true" : "false"),
            new("email", filter.EmailTerm),
            new("group", groupId?.ToString("D")),
            new("name", filter.NameTerm),
        ]);
    }

    private static (string? Name, string? Email) Terms(string trimmed)
    {
        var folded = ContactSearchKey.Fold(trimmed);
        var name = folded.Length == 0 ? null : folded;
        var email = trimmed.All(static c => c is >= (char)0x21 and <= (char)0x7E) ? ContactRules.AsciiLower(trimmed) : null;
        return (name, email);
    }
}
