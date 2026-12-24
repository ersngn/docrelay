using System.Globalization;
using System.Text.RegularExpressions;
using DocRelay.Audit.Contracts;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;

namespace DocRelay.Workspaces.Application.Activity;

/// <summary>
/// <c>listActivity</c> (U01 design §5.5, CR-U01-01; owned by Workspaces under OD-U01-8): the entered workspace's audit activity through
/// the Audit read port. Raw query values; the validator applies the rules of <see cref="ActivityFilters"/> first.
/// </summary>
public sealed record ListActivityQuery(
    Guid WorkspaceId, PageRequest Page, string? CollectionId, string? ResourceId, string? From, string? To, string? Action)
    : IQuery<Page<ActivityItem>>
{
    public override string ToString() => $"{nameof(ListActivityQuery)} {{ redacted }}";
}

/// <summary>One activity item: identifiers and allow-listed codes only (API-26).</summary>
public sealed record ActivityItem(
    Guid Id, string ActorType, Guid? ActorId, string Action, string ResourceType, Guid? ResourceId, DateTimeOffset OccurredAt,
    string Outcome, string? ReasonCode, Guid CorrelationId);

/// <summary>The filter rules of <c>listActivity</c> (U01 design §5.5): one definition for the validator and the handler.</summary>
public static partial class ActivityFilters
{
    public const string ListName = "audit.activity";
    public const string Sort = "occurred_at.desc,id.desc";
    public const int ActionMaxLength = 100;

    /// <summary>RFC 3339 date-time with an explicit offset (the contract's <c>format: date-time</c>).</summary>
    public static bool TryInstant(string? value, out DateTimeOffset? instant)
    {
        instant = null;
        if (value is null)
        {
            return true;
        }

        if (!Rfc3339().IsMatch(value)
            || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return false;
        }

        instant = parsed.ToUniversalTime();
        return true;
    }

    public static bool TryResourceId(string? value, out Guid? id)
    {
        id = null;
        if (value is null)
        {
            return true;
        }

        if (!Guid.TryParseExact(value, "D", out var parsed))
        {
            return false;
        }

        id = parsed;
        return true;
    }

    /// <summary>The action-code pattern of the audit catalog; an unknown but well-formed code matches nothing.</summary>
    public static bool IsActionCode(string? value) => value is null || (value.Length <= ActionMaxLength && ActionCode().IsMatch(value));

    /// <summary>The effective filter (the validator has run), or null when a value is unusable.</summary>
    public static ActivityFilter? Effective(ListActivityQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return TryResourceId(query.ResourceId, out var resource) && TryInstant(query.From, out var from) && TryInstant(query.To, out var to)
               && IsActionCode(query.Action) && query.CollectionId is null
            ? new ActivityFilter(resource, query.Action, from, to)
            : null;
    }

    public static string Digest(ActivityFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return FilterDigest.Compute(
        [
            new("action", filter.Action),
            new("from", filter.From?.ToString("O", CultureInfo.InvariantCulture)),
            new("resourceId", filter.ResourceId?.ToString("D")),
            new("to", filter.To?.ToString("O", CultureInfo.InvariantCulture)),
        ]);
    }

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?(Z|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Rfc3339();

    [GeneratedRegex(@"^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex ActionCode();
}

/// <summary>
/// ListActivity (U01 design §5.5): keyset over (<c>occurred_at</c> DESC, <c>id</c> DESC) through <see cref="IActivityQuery"/>, with a
/// cursor bound to the workspace scope, the actor, the list, the digest of every effective filter and the sort. Not a snapshot: rows
/// recorded later with an older occurrence appear on later pages, rows newer than the first page do not (API guide).
/// </summary>
public sealed class ListActivityHandler(IActivityQuery activity, ICursorProtector cursors, IWorkspaceScope scope, ICurrentActor actor)
    : IQueryHandler<ListActivityQuery, Page<ActivityItem>>
{
    public async Task<Result<Page<ActivityItem>>> HandleAsync(ListActivityQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (ActivityFilters.Effective(query) is not { } filter)
        {
            return Error.Validation([new FieldError("filter", FieldErrorCodes.Invalid)]); // unreachable after the validator
        }

        var binding = CursorBinding.ForCurrent(scope, actor, ActivityFilters.ListName, ActivityFilters.Digest(filter), ActivityFilters.Sort);
        ActivityPosition? after = null;
        if (query.Page.Cursor is { } cursor)
        {
            if (!cursors.TryUnprotect(cursor, binding, out var position))
            {
                return Error.InvalidCursor;
            }

            after = new ActivityPosition(position.Timestamp, position.Id);
        }

        var rows = await activity.ListAsync(filter, after, query.Page.Limit + 1, cancellationToken).ConfigureAwait(false);
        var items = rows.Take(query.Page.Limit).Select(static r => new ActivityItem(
            r.Id, r.ActorType, r.ActorId, r.Action, r.ResourceType, r.ResourceId, r.OccurredAt, r.Outcome, r.ReasonCode, r.CorrelationId)).ToList();
        var next = rows.Length > query.Page.Limit
            ? cursors.Protect(binding, new KeysetPosition(items[^1].OccurredAt, items[^1].Id))
            : null;
        return new Page<ActivityItem>(items, next);
    }
}
