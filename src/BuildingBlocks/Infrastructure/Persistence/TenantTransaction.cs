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

    /// <summary>The random token this transaction proves its identity with at the commit (<see cref="TransactionOwnership"/>).</summary>
    public string OwnershipToken { get; } = TransactionOwnership.NewToken();

    /// <summary>Set once the first scope statement stored the token on the server; never stored again by a later adoption.</summary>
    public bool IsOwnershipEstablished { get; set; }

    /// <summary>Set when the outcome was decided while an operation, a SaveChanges or a command of this transaction was
    /// still running (an unawaited child): its contexts can never be reset safely.</summary>
    public bool WorkStillRunning { get; set; }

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

    /// <summary>True once any context has an enlistment record (pending or completed).</summary>
    public bool HasEnlistments
    {
        get
        {
            lock (_enlisted)
            {
                return _enlisted.Count > 0;
            }
        }
    }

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

/// <summary>
/// A joined operation in progress. A nested join runs inside it (one at a time: its child lease); its own operations
/// never overlap. Held in the executor's async-local, so it flows into the operation's work (and into child tasks that
/// work starts). The child lease and the operation's completion are <b>one</b> atomic state (P1-D final review §2): a
/// child is either admitted before the operation finished, and then reported by <see cref="Finish"/> (which
/// disqualifies the transaction), or refused. No interleaving admits a late child that <see cref="Finish"/> missed.
/// </summary>
internal sealed class JoinedOperation(TenantTransaction transaction)
{
    private const int Idle = 0;
    private const int ChildBusy = 1;
    private const int Finished = 2;
    private const int FinishedWhileBusy = 3;

    private int _state;

    public TenantTransaction Transaction { get; } = transaction;

    /// <summary>Takes the single child lease: only while the operation is running and no child holds it.</summary>
    public bool TryEnterChild() => Interlocked.CompareExchange(ref _state, ChildBusy, Idle) == Idle;

    /// <summary>Returns the child lease (a finished operation stays finished).</summary>
    public void ExitChild()
    {
        if (Interlocked.CompareExchange(ref _state, Idle, ChildBusy) != ChildBusy)
        {
            Interlocked.CompareExchange(ref _state, Finished, FinishedWhileBusy);
        }
    }

    /// <summary>Marks the operation finished, atomically with the child lease; true if a child operation it started is
    /// still running (an overlap). After this, no child lease is ever lent.</summary>
    public bool Finish()
    {
        while (true)
        {
            var current = Volatile.Read(ref _state);
            var next = current switch
            {
                Idle => Finished,
                ChildBusy => FinishedWhileBusy,
                _ => current,
            };
            if (next == current || Interlocked.CompareExchange(ref _state, next, current) == current)
            {
                return next == FinishedWhileBusy;
            }
        }
    }
}

/// <summary>
/// The scope marker of one executor generation: authorizes commands only until the generation ends, and admits them
/// only until its outcome is being decided (P1-D final review §4). It counts the generation's EF commands in flight;
/// closing the admission and reading that count are one atomic step, so a command is either admitted before the outcome
/// (and then seen as in flight) or refused; SaveChanges calls of enlisted contexts are admitted and counted the same way.
/// The drain action (the release of a connection still in use) is the only reference it ever holds, and only until the
/// last command ends.
/// </summary>
internal sealed class ScopeMarker
{
    private readonly Lock _gate = new();
    private int _ended;
    private bool _closed;
    private int _inFlight;
    private int _saving;
    private Action? _onDrained;

    public bool IsLive => Volatile.Read(ref _ended) == 0;

    public void End() => Interlocked.Exchange(ref _ended, 1);

    /// <summary>Admits a command: only while the generation is live and its outcome is not being decided.</summary>
    public bool TryBeginCommand()
    {
        lock (_gate)
        {
            if (_closed || !IsLive)
            {
                return false;
            }

            _inFlight++;
            return true;
        }
    }

    /// <summary>An admitted command ended (executed, failed, cancelled, or its reader is being disposed).</summary>
    public void EndCommand()
    {
        Action? drained = null;
        lock (_gate)
        {
            if (_inFlight == 0)
            {
                return;
            }

            if (--_inFlight == 0 && _closed)
            {
                drained = _onDrained;
                _onDrained = null;
            }
        }

        drained?.Invoke();
    }

    /// <summary>Admits a SaveChanges of an enlisted context (it can be in progress without any command in flight).</summary>
    public bool TryBeginSave()
    {
        lock (_gate)
        {
            if (_closed || !IsLive)
            {
                return false;
            }

            _saving++;
            return true;
        }
    }

    public void EndSave()
    {
        lock (_gate)
        {
            if (_saving > 0)
            {
                _saving--;
            }
        }
    }

    /// <summary>Closes the admission for good; true if a command or a SaveChanges is still in progress.</summary>
    public bool CloseAdmission()
    {
        lock (_gate)
        {
            _closed = true;
            return _inFlight > 0 || _saving > 0;
        }
    }

    public bool IsClosed
    {
        get
        {
            lock (_gate)
            {
                return _closed;
            }
        }
    }

    /// <summary>A command admitted earlier is still using the connection.</summary>
    public bool Busy
    {
        get
        {
            lock (_gate)
            {
                return _inFlight > 0;
            }
        }
    }

    /// <summary>Runs <paramref name="action"/> once no command is in flight: now, or when the last one ends.</summary>
    public void WhenDrained(Action action)
    {
        lock (_gate)
        {
            if (_inFlight > 0)
            {
                _onDrained = action;
                return;
            }
        }

        action();
    }
}
