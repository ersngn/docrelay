using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DocRelay.BuildingBlocks.Infrastructure.ControlPlane;

/// <summary>
/// Fail closed: every EF command of a control-plane context must run inside the active control-plane transaction. The
/// guard also reports a failed or cancelled command of that transaction to the executor: PostgreSQL has then aborted the
/// transaction (no savepoints), and a later COMMIT would silently roll back, so the executor refuses to commit.
/// </summary>
public sealed class ControlPlaneCommandGuard(Func<ControlPlaneTransaction> executor) : DbCommandInterceptor
{
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Require(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Require(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Require(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Require(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Require(command);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData,
        InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Require(command);
        return ValueTask.FromResult(result);
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData) => Failed(command);

    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Failed(command);
        return Task.CompletedTask;
    }

    public override void CommandCanceled(DbCommand command, CommandEndEventData eventData) => Failed(command);

    public override Task CommandCanceledAsync(DbCommand command, CommandEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Failed(command);
        return Task.CompletedTask;
    }

    private void Failed(DbCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        executor().CommandFailed(command.Transaction);
    }

    private void Require(DbCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Transaction is null || !ReferenceEquals(command.Transaction, executor().Current))
        {
            throw new InvalidOperationException("Control-plane commands must run inside the active control-plane transaction (fail closed).");
        }
    }
}
