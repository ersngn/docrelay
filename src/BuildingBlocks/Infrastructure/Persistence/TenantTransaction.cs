using System.Data.Common;
using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// One generation of the tenant executor (<see cref="TenantUnitOfWork"/>): a physical connection, its transaction, the
/// contexts enlisted in it and whether any of its commands failed. A new object per transaction, so state never leaks
/// into the next one. Npgsql reuses one <see cref="NpgsqlTransaction"/> object per pooled physical connection, so the
/// provider object alone never identifies a transaction: scope markers and failure reports are bound to this generation
/// and count only while it is live (<see cref="Owns"/>).
/// </summary>
internal sealed class TenantTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction, bool joinable, object flow)
{
    private readonly List<Enlistment> _enlisted = [];
    private bool _enlistmentClosed;
    private int _failed;
    private int _topLevelBusy;

    public NpgsqlConnection Connection { get; } = connection;

    public NpgsqlTransaction Transaction { get; } = transaction;

    /// <summary>
    /// True for a unit of work (pipeline): module contexts may join it. False for a standalone transaction, which is
    /// exclusive: a nested tenant transaction is rejected (F02).
    /// </summary>
    public bool Joinable { get; } = joinable;

    /// <summary>The async flow that owns the transaction: only it (and flows it starts) may join; any other flow, and any
    /// flow of an ended generation, is rejected.</summary>
    public object Flow { get; } = flow;

    /// <summary>
    /// The scope interceptor's marker for this generation. Deliberately a tiny object with no reference back to the
    /// generation or its contexts: the marker lives as long as Npgsql's reused provider transaction object (the physical
    /// connection), so it must not keep a request's contexts and services alive.
    /// </summary>
    public ScopeMarker Marker { get; } = new();

    /// <summary>A command or SaveChanges failed or was cancelled, a context could not join, or an unsupported overlapping
    /// operation was rejected: the transaction must not commit.</summary>
    public bool Failed => Volatile.Read(ref _failed) != 0;

    public bool IsLive => Marker.IsLive;

    /// <summary>Set the moment the server confirmed the COMMIT; nothing after it can turn the commit into a failure.</summary>
    public bool Committed { get; set; }

    /// <summary>Set when the server already ended the transaction (its COMMIT failed): there is nothing to roll back.</summary>
    public bool EndedByServer { get; set; }

    public void MarkFailed() => Interlocked.Exchange(ref _failed, 1);

    /// <summary>Ends the generation: its marker stops authorizing.</summary>
    public void End() => Marker.End();

    /// <summary>Whether <paramref name="candidate"/> is this live generation's transaction.</summary>
    public bool Owns(DbTransaction? candidate) => IsLive && candidate is not null && ReferenceEquals(candidate, Transaction);

    /// <summary>Records a failed or cancelled command of this generation (the scope interceptor reports every one).</summary>
    public void ReportFailure(DbTransaction? candidate)
    {
        if (Owns(candidate))
        {
            MarkFailed();
        }
    }

    /// <summary>
    /// The single top-level operation lease: joined operations of the owner's work run one at a time. A database
    /// operation never overlaps another on the same physical connection (EF contexts and Npgsql connections are not
    /// thread-safe); an overlapping one is rejected (fail closed), not serialized.
    /// </summary>
    public bool TryEnterTopLevel() => Interlocked.CompareExchange(ref _topLevelBusy, 1, 0) == 0;

    public void ExitTopLevel() => Volatile.Write(ref _topLevelBusy, 0);

    /// <summary>The context's enlistment record, if any (pending or completed).</summary>
    public Enlistment? Find(TenantDbContext context)
    {
        lock (_enlisted)
        {
            return _enlisted.Find(e => ReferenceEquals(e.Context, context));
        }
    }

    /// <summary>
    /// Records <paramref name="context"/> before any of its state changes, so cleanup always resets it. Atomic: returns
    /// null if the context was recorded meanwhile (two racing joins never both record it). Refused once cleanup took the
    /// records, because a late enlistment would otherwise escape the reset.
    /// </summary>
    public Enlistment? TryRecord(TenantDbContext context, bool autoSavepoints)
    {
        lock (_enlisted)
        {
            if (_enlistmentClosed)
            {
                throw new InvalidOperationException("The tenant transaction has ended; no context can enlist in it any more.");
            }

            if (_enlisted.Exists(e => ReferenceEquals(e.Context, context)))
            {
                return null;
            }

            var enlistment = new Enlistment(context, autoSavepoints);
            _enlisted.Add(enlistment);
            return enlistment;
        }
    }

    /// <summary>Takes every enlistment record for the final reset, clears the list (no reference survives the end) and
    /// refuses later enlistments.</summary>
    public Enlistment[] TakeEnlisted()
    {
        lock (_enlisted)
        {
            _enlistmentClosed = true;
            var all = _enlisted.ToArray();
            _enlisted.Clear();
            return all;
        }
    }
}

/// <summary>
/// A context enlisted in a tenant transaction, with the savepoint setting it had before enlistment. It is
/// <see cref="Completed"/> only once the context has adopted the transaction (scope applied); until then it is pending,
/// and no operation may treat the context as joined.
/// </summary>
internal sealed class Enlistment(TenantDbContext context, bool autoSavepoints)
{
    private int _completed;

    public TenantDbContext Context { get; } = context;

    public bool AutoSavepoints { get; } = autoSavepoints;

    public bool Completed => Volatile.Read(ref _completed) != 0;

    public void Complete() => Volatile.Write(ref _completed, 1);
}

/// <summary>A joined operation in progress. A nested join runs inside it (one at a time: its child lease); its own
/// operations never overlap. Held in the executor's async-local, so it flows into the operation's work (and into child
/// tasks that work starts; once the operation finished, such a child can no longer use it).</summary>
internal sealed class JoinedOperation(TenantTransaction transaction)
{
    private int _childBusy;
    private int _finished;

    public TenantTransaction Transaction { get; } = transaction;

    /// <summary>The operation returned: a child task it started that is still running must not use it any more.</summary>
    public bool Finished => Volatile.Read(ref _finished) != 0;

    /// <summary>A nested join takes this operation's single child lease, only while the operation is still running.</summary>
    public bool TryEnterChild() => !Finished && Interlocked.CompareExchange(ref _childBusy, 1, 0) == 0;

    public void ExitChild() => Volatile.Write(ref _childBusy, 0);

    /// <summary>Marks the operation finished; true if a child operation it started is still running (an overlap).</summary>
    public bool Finish()
    {
        Volatile.Write(ref _finished, 1);
        return Volatile.Read(ref _childBusy) != 0;
    }
}

/// <summary>The scope marker of one executor generation: authorizes commands only until the generation ends.</summary>
internal sealed class ScopeMarker
{
    private int _ended;

    public bool IsLive => Volatile.Read(ref _ended) == 0;

    public void End() => Interlocked.Exchange(ref _ended, 1);
}
