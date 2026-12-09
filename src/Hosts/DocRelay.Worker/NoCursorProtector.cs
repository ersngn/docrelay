using DocRelay.BuildingBlocks.Application.Pagination;

namespace DocRelay.Worker;

/// <summary>
/// The Worker serves no HTTP list and holds no API key ring (separate key directories, I02/I01-T04), yet it composes
/// every module's request handlers. List handlers depend on <see cref="ICursorProtector"/>, so the Worker registers this
/// fail-closed implementation: it never issues a cursor and accepts none (W01).
/// </summary>
internal sealed class NoCursorProtector : ICursorProtector
{
    public string Protect(CursorBinding binding, KeysetPosition position) =>
        throw new InvalidOperationException("The Worker issues no pagination cursors.");

    public bool TryUnprotect(string cursor, CursorBinding expected, out KeysetPosition position)
    {
        position = default;
        return false;
    }
}
