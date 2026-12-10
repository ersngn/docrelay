using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Transactions;

namespace DocRelay.Workspaces.Application.Directory;

/// <summary>ListWorkspaces (FR-004, AUTH-04): the caller's active memberships of active workspaces, cursor-paged.</summary>
public sealed record ListWorkspacesQuery(PageRequest Page) : IQuery<Page<DirectoryEntry>>;

/// <summary>Any business user may list their own directory; no workspace scope is entered.</summary>
public sealed class ListWorkspacesAuthorizer : IRequestAuthorizer<ListWorkspacesQuery>
{
    public Task<AuthorizationDecision> AuthorizeAsync(ListWorkspacesQuery request, ICurrentActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return Task.FromResult(WorkspaceActor.BusinessUserId(actor) is null
            ? AuthorizationDecision.Deny(Error.Forbidden)
            : AuthorizationDecision.Allow());
    }
}

/// <summary>
/// Reads the directory in one rollback-only control-plane read for the verified user. The cursor is bound to the audience,
/// subject, list, filters and sort (never to a workspace); its position is the last workspace id (UUIDv7).
/// </summary>
public sealed class ListWorkspacesHandler(
    ICurrentActor actor, IMembershipDirectory directory, IControlPlaneTransaction transaction, ICursorProtector cursors)
    : IQueryHandler<ListWorkspacesQuery, Page<DirectoryEntry>>
{
    public const string ListName = "workspaces.directory";

    public const string Sort = "id.asc";

    public async Task<Result<Page<DirectoryEntry>>> HandleAsync(ListWorkspacesQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var userId = WorkspaceActor.BusinessUserId(actor) ?? throw new InvalidOperationException("The authorizer admits business users only.");
        var binding = DirectoryCursorBinding.ForActor(actor, ListName, FilterDigest.None, Sort);
        var start = CursorPaging.Start(cursors, query.Page, binding);
        if (!start.IsSuccess)
        {
            return start.Error;
        }

        var rows = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(userId), async ct =>
            TransactionOutcome.Rollback(await directory.ListAsync(userId, start.Value?.Id, query.Page.Limit + 1, ct).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
        return CursorPaging.ToPage(rows, query.Page.Limit, static e => new KeysetPosition(UuidV7.Timestamp(e.Id), e.Id), cursors, binding);
    }
}

internal static class UuidV7
{
    /// <summary>The Unix-millisecond timestamp in the first 48 bits of a UUIDv7.</summary>
    public static DateTimeOffset Timestamp(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        long ms = 0;
        for (var i = 0; i < 6; i++)
        {
            ms = (ms << 8) | bytes[i];
        }

        return DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }
}
