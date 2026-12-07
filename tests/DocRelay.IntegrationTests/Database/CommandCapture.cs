using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DocRelay.IntegrationTests.Database;

/// <summary>Records the exact SQL text of every command an EF context sends (test only; never parameter values).</summary>
internal sealed class CommandCapture : DbCommandInterceptor
{
    public ConcurrentQueue<string> Commands { get; } = new();

    public void Clear() => Commands.Clear();

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Commands.Enqueue(command.CommandText);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Commands.Enqueue(command.CommandText);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Commands.Enqueue(command.CommandText);
        return ValueTask.FromResult(result);
    }
}

/// <summary>Records savepoints EF creates inside an externally owned transaction (each costs extra round trips).</summary>
internal sealed class SavepointCapture : DbTransactionInterceptor
{
    public ConcurrentQueue<string> Savepoints { get; } = new();

    public override ValueTask<InterceptionResult> CreatingSavepointAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        Savepoints.Enqueue("savepoint");
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult CreatingSavepoint(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
    {
        Savepoints.Enqueue("savepoint");
        return result;
    }
}
