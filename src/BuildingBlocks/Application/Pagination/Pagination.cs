using System.Security.Cryptography;
using System.Text;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;

namespace DocRelay.BuildingBlocks.Application.Pagination;

/// <summary>Keyset position of the last returned row: stable <c>(timestamp, id)</c> order (API guide §2).</summary>
public readonly record struct KeysetPosition(DateTimeOffset Timestamp, Guid Id);

/// <summary>
/// Everything a cursor is bound to. A cursor is only accepted for a request with an identical binding,
/// so it cannot be replayed across workspaces, callers, lists, filters or sort orders (API-23).
/// </summary>
public sealed record CursorBinding(Guid WorkspaceId, ActorAudience Audience, string SubjectId, string List, string FilterDigest, string Sort)
{
    /// <summary>Binding for the authorized workspace scope and current actor; fails closed without either.</summary>
    public static CursorBinding ForCurrent(IWorkspaceScope scope, ICurrentActor actor, string list, string filterDigest, string sort)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(list);
        ArgumentException.ThrowIfNullOrWhiteSpace(filterDigest);
        ArgumentException.ThrowIfNullOrWhiteSpace(sort);

        var workspaceId = scope.WorkspaceId
            ?? throw new InvalidOperationException("Paged tenant queries require an authorized workspace scope.");
        var subject = actor.IsAuthenticated && !string.IsNullOrEmpty(actor.SubjectId)
            ? actor.SubjectId
            : throw new InvalidOperationException("Paged tenant queries require an authenticated actor.");
        return new(workspaceId, actor.Audience, subject, list, filterDigest, sort);
    }
}

public static class DirectoryCursorBinding
{
    /// <summary>
    /// Binding for a list that belongs to the actor, not to a workspace (the W01 workspace directory). It uses
    /// <see cref="Guid.Empty"/>, which can never be a tenant binding (an authorized workspace is never empty), so such a cursor
    /// is never accepted by a tenant list and vice versa; it is bound to the audience, subject, list, filters and sort.
    /// </summary>
    public static CursorBinding ForActor(ICurrentActor actor, string list, string filterDigest, string sort)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(list);
        ArgumentException.ThrowIfNullOrWhiteSpace(filterDigest);
        ArgumentException.ThrowIfNullOrWhiteSpace(sort);
        var subject = actor.IsAuthenticated && !string.IsNullOrEmpty(actor.SubjectId)
            ? actor.SubjectId
            : throw new InvalidOperationException("Actor-owned lists require an authenticated actor.");
        return new(Guid.Empty, actor.Audience, subject, list, filterDigest, sort);
    }
}

/// <summary>Protects (signs and encrypts) cursors. Implemented at the HTTP edge with ASP.NET Core Data Protection.</summary>
public interface ICursorProtector
{
    string Protect(CursorBinding binding, KeysetPosition position);

    /// <summary>False for any tampered, foreign-key-ring or differently bound cursor.</summary>
    bool TryUnprotect(string cursor, CursorBinding expected, out KeysetPosition position);
}

public sealed record PageRequest(int Limit, string? Cursor)
{
    public const int DefaultLimit = 25;
    public const int MaxLimit = 100;
    public const int MaxCursorLength = 2048;
}

/// <summary>List response shape: <c>items</c> and <c>nextCursor</c> (null at the end); no total by default.</summary>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);

public static class FilterDigest
{
    /// <summary>
    /// Canonical, order-independent digest of the effective filters (after defaults are applied).
    /// Names are case-sensitive; null and absent are the same.
    /// </summary>
    public static string Compute(IEnumerable<KeyValuePair<string, string?>> filters)
    {
        ArgumentNullException.ThrowIfNull(filters);
        var canonical = string.Join('\n', filters
            .Where(static f => f.Value is not null)
            .OrderBy(static f => f.Key, StringComparer.Ordinal)
            .Select(static f => $"{f.Key.Length}:{f.Key}={f.Value!.Length}:{f.Value}"));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    public static string None { get; } = Compute([]);
}

public static class CursorPaging
{
    /// <summary>Decodes the request cursor for this binding: null for the first page, 400 <c>INVALID_CURSOR</c> otherwise.</summary>
    public static Result<KeysetPosition?> Start(ICursorProtector protector, PageRequest request, CursorBinding binding)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(binding);

        if (request.Cursor is null)
        {
            return (KeysetPosition?)null;
        }

        return protector.TryUnprotect(request.Cursor, binding, out var position)
            ? (KeysetPosition?)position
            : Error.InvalidCursor;
    }

    /// <summary>
    /// Builds a page from up to <c>limit + 1</c> rows fetched in keyset order: the extra row only signals that
    /// another page exists, and the cursor points at the last row returned.
    /// </summary>
    public static Page<T> ToPage<T>(IReadOnlyList<T> rowsPlusOne, int limit, Func<T, KeysetPosition> positionOf, ICursorProtector protector, CursorBinding binding)
    {
        ArgumentNullException.ThrowIfNull(rowsPlusOne);
        ArgumentNullException.ThrowIfNull(positionOf);
        ArgumentNullException.ThrowIfNull(protector);

        if (rowsPlusOne.Count <= limit)
        {
            return new(rowsPlusOne, null);
        }

        var items = rowsPlusOne.Take(limit).ToList();
        return new(items, protector.Protect(binding, positionOf(items[^1])));
    }
}
