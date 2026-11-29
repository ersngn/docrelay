using DocRelay.BuildingBlocks.Application.Transactions;

namespace DocRelay.IntegrationTests.Idempotency;

/// <summary>
/// TEST DOUBLE for in-memory pipeline tests that have no database: tracks begin, commit and rollback so the
/// F03 suites keep exercising the pipeline. Real transaction behavior is proven on PostgreSQL (UnitOfWorkTests).
/// </summary>
public sealed class TestTenantUnitOfWork : ITenantUnitOfWork
{
    public bool IsAvailable => true;

    public bool IsActive { get; private set; }

    public int Commits { get; private set; }

    public int Rollbacks { get; private set; }

    public Task BeginAsync(CancellationToken cancellationToken)
    {
        if (IsActive)
        {
            throw new InvalidOperationException("Nested unit of work.");
        }

        IsActive = true;
        return Task.CompletedTask;
    }

    public Task CommitAsync(CancellationToken cancellationToken)
    {
        IsActive = false;
        Commits++;
        return Task.CompletedTask;
    }

    public Task RollbackAsync(CancellationToken cancellationToken)
    {
        if (IsActive)
        {
            Rollbacks++;
        }

        IsActive = false;
        return Task.CompletedTask;
    }
}
