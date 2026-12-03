using DocRelay.BuildingBlocks.Application.Transactions;

namespace DocRelay.IntegrationTests.Idempotency;

/// <summary>
/// TEST DOUBLE for in-memory pipeline tests that have no database: runs the work and counts the outcome (commit or
/// rollback, an exception counting as rollback) so the F03 suites keep exercising the pipeline. Real transaction
/// behaviour is proven on PostgreSQL (<c>TenantTransactionExecutorTests</c>, <c>UnitOfWorkAndIdempotencyTests</c>).
/// </summary>
public sealed class TestTenantUnitOfWork : ITenantUnitOfWork
{
    public bool IsAvailable => true;

    public bool IsActive { get; private set; }

    public int Commits { get; private set; }

    public int Rollbacks { get; private set; }

    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (IsActive)
        {
            throw new InvalidOperationException("Nested unit of work.");
        }

        IsActive = true;
        try
        {
            var outcome = await work(cancellationToken);
            if (outcome.Commits)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Commits++;
            }
            else
            {
                Rollbacks++;
            }

            return outcome.Value;
        }
        catch
        {
            Rollbacks++;
            throw;
        }
        finally
        {
            IsActive = false;
        }
    }
}
