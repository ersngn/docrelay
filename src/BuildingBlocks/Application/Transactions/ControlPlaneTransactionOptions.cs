namespace DocRelay.BuildingBlocks.Application.Transactions;

/// <summary>
/// The scope of one control-plane transaction (ADR-015 §2): either unscoped (no <c>app.user_id</c>, for a restricted
/// global lookup) or for exactly one server-established account. The user is fixed for the whole transaction and is
/// set transaction-locally when it begins.
/// </summary>
public sealed record ControlPlaneTransactionOptions
{
    private ControlPlaneTransactionOptions(Guid? userId, bool canCommit)
    {
        UserId = userId;
        CanCommit = canCommit;
    }

    /// <summary>No control-plane user: row-level policies that need one fail closed. The transaction may commit.</summary>
    public static ControlPlaneTransactionOptions Unscoped { get; } = new(userId: null, canCommit: true);

    /// <summary>
    /// No control-plane user, and never committed: for lookups whose work always returns a rollback outcome. A commit
    /// outcome is refused (ADR-015 A4.6).
    /// </summary>
    public static ControlPlaneTransactionOptions UnscopedRollbackOnly { get; } = new(userId: null, canCommit: false);

    public Guid? UserId { get; }

    /// <summary>Whether the work may return a commit outcome.</summary>
    public bool CanCommit { get; }

    /// <summary>A transaction for one server-established account id (never a client-supplied value).</summary>
    public static ControlPlaneTransactionOptions ForUser(Guid userId) =>
        userId == Guid.Empty ? throw new ArgumentException("A server-established user id is required.", nameof(userId)) : new(userId, canCommit: true);
}
