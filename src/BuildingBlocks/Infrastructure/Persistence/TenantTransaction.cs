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
    private int _failed;
    private int _ended;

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

    /// <summary>Every context whose connection or transaction was touched, in enlistment order (reset at the end).</summary>
    public List<Enlistment> Enlisted { get; } = [];

    /// <summary>A command failed or was cancelled, or a context could not join: PostgreSQL may have aborted the
    /// transaction, so it must not commit.</summary>
    public bool Failed => Volatile.Read(ref _failed) != 0;

    public bool IsLive => Volatile.Read(ref _ended) == 0;

    /// <summary>Set once the server confirmed the commit; cleanup then keeps the (consistent) change trackers.</summary>
    public bool Committed { get; set; }

    /// <summary>Set when the server already ended the transaction (its COMMIT failed): there is nothing to roll back.</summary>
    public bool EndedByServer { get; set; }

    public void MarkFailed() => Interlocked.Exchange(ref _failed, 1);

    public void End() => Interlocked.Exchange(ref _ended, 1);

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
