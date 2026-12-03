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
internal sealed class TenantTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction, bool joinable, object? flow)
{
    private readonly List<Enlistment> _enlisted = [];
    private int _failed;

    public NpgsqlConnection Connection { get; } = connection;

    public NpgsqlTransaction Transaction { get; } = transaction;

    /// <summary>
    /// True for a unit of work (pipeline or explicit owner): module contexts may join it. False for a standalone
    /// transaction, which is exclusive: a nested tenant transaction is rejected (F02).
    /// </summary>
    public bool Joinable { get; } = joinable;

    /// <summary>The async flow that owns the transaction; joins from any other flow are rejected. Null only for the
    /// test-choreography steps (<see cref="TenantUnitOfWork.BeginAsync"/>).</summary>
    public object? Flow { get; } = flow;

    /// <summary>
    /// The scope interceptor's marker for this generation. Deliberately a tiny object with no reference back to the
    /// generation or its contexts: the marker lives as long as Npgsql's reused provider transaction object (the physical
    /// connection), so it must not keep a request's contexts and services alive (P1-D review).
    /// </summary>
    public ScopeMarker Marker { get; } = new();

    /// <summary>A command failed or was cancelled, or a context could not join: PostgreSQL may have aborted the
    /// transaction, so it must not commit.</summary>
    public bool Failed => Volatile.Read(ref _failed) != 0;

    public bool IsLive => Marker.IsLive;

    /// <summary>Set once the server confirmed the commit; cleanup then keeps the (consistent) change trackers.</summary>
    public bool Committed { get; set; }

    /// <summary>Set when the server already ended the transaction (its COMMIT failed): there is nothing to roll back.</summary>
    public bool EndedByServer { get; set; }

    public void MarkFailed() => Interlocked.Exchange(ref _failed, 1);

    /// <summary>Ends the generation: its marker stops authorizing and its enlistment records are released.</summary>
    public void End() => Marker.End();

    /// <summary>Records <paramref name="context"/> before any of its state changes; false if it is already enlisted.
    /// Thread-safe: parallel joins from the owner's flow can never lose a record (every record is reset at the end).</summary>
    public bool TryEnlist(TenantDbContext context, bool autoSavepoints)
    {
        lock (_enlisted)
        {
            if (_enlisted.Exists(e => ReferenceEquals(e.Context, context)))
            {
                return false;
            }

            _enlisted.Add(new Enlistment(context, autoSavepoints));
            return true;
        }
    }

    public bool IsEnlisted(TenantDbContext context)
    {
        lock (_enlisted)
        {
            return _enlisted.Exists(e => ReferenceEquals(e.Context, context));
        }
    }

    /// <summary>Takes every enlistment record for the final reset and clears the list (no reference survives the end).</summary>
    public Enlistment[] TakeEnlisted()
    {
        lock (_enlisted)
        {
            var all = _enlisted.ToArray();
            _enlisted.Clear();
            return all;
        }
    }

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
}

/// <summary>A context enlisted in a tenant transaction, with the savepoint setting it had before enlistment.</summary>
internal sealed record Enlistment(TenantDbContext Context, bool AutoSavepoints);

/// <summary>The scope marker of one executor generation: authorizes commands only until the generation ends.</summary>
internal sealed class ScopeMarker
{
    private int _ended;

    public bool IsLive => Volatile.Read(ref _ended) == 0;

    public void End() => Interlocked.Exchange(ref _ended, 1);
}
