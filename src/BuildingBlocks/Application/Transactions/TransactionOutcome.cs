namespace DocRelay.BuildingBlocks.Application.Transactions;

/// <summary>
/// The explicit result of transactional work: its value and whether the transaction commits. A successful callback
/// never commits implicitly; denied, read-only and failed operations return <see cref="TransactionOutcome.Rollback{T}"/>.
/// </summary>
public readonly record struct TransactionOutcome<T>(T Value, bool Commits);

/// <summary>Creates <see cref="TransactionOutcome{T}"/> values.</summary>
public static class TransactionOutcome
{
    public static TransactionOutcome<T> Commit<T>(T value) => new(value, true);

    public static TransactionOutcome<T> Rollback<T>(T value) => new(value, false);
}
