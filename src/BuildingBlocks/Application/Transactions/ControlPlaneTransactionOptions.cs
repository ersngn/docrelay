namespace DocRelay.BuildingBlocks.Application.Transactions;

/// <summary>
/// The scope of one control-plane transaction (ADR-015 §2): either unscoped (no <c>app.user_id</c>, for a restricted
/// global lookup) or for exactly one server-established account. The user is fixed for the whole transaction and is
/// set transaction-locally when it begins.
/// </summary>
public sealed record ControlPlaneTransactionOptions
{
    private ControlPlaneTransactionOptions(Guid? userId) => UserId = userId;

    /// <summary>No control-plane user: row-level policies that need one fail closed.</summary>
    public static ControlPlaneTransactionOptions Unscoped { get; } = new((Guid?)null);

    public Guid? UserId { get; }

    /// <summary>A transaction for one server-established account id (never a client-supplied value).</summary>
    public static ControlPlaneTransactionOptions ForUser(Guid userId) =>
        userId == Guid.Empty ? throw new ArgumentException("A server-established user id is required.", nameof(userId)) : new(userId);
}
