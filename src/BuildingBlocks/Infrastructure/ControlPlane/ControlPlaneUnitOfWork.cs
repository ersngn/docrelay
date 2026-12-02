using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.ControlPlane;

/// <summary>
/// One control-plane transaction on one physical <c>docrelay_control</c> connection (ADR-015 §2, §8). The owning
/// command begins it, enlists its module context, and commits once: account, token state and the encrypted outbound
/// message therefore commit or roll back together, and nothing (including ASP.NET Core Identity's store calls)
/// commits on its own.
/// <list type="bullet">
/// <item>At the start of every transaction, and only here, <c>set_config('app.user_id', $1, true)</c> runs with a
/// bind parameter when <see cref="ControlPlaneScope"/> holds a server-established user (architecture guardrail). The
/// setting is transaction-local, so it disappears on commit or rollback and never reaches the next pooled use.</item>
/// <item>The unit of work can be used again after it ends (for example: a read-only lookup without a user, then the
/// write with the user it found).</item>
/// </list>
/// </summary>
public sealed class ControlPlaneUnitOfWork(ControlPlaneDataSource dataSource, ControlPlaneScope scope) : IAsyncDisposable
{
    private const string SetUserSql = "SELECT set_config('app.user_id', $1, true)";

    private NpgsqlConnection? _connection;
    private NpgsqlTransaction? _transaction;

    public bool IsActive => _transaction is not null;

    internal DbTransaction? Transaction => _transaction;

    public async Task BeginAsync(CancellationToken cancellationToken)
    {
        if (_transaction is not null)
        {
            throw new InvalidOperationException("A control-plane transaction is already active in this scope.");
        }

        _connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _transaction = await _connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (scope.UserId is { } userId)
            {
                await using var set = new NpgsqlCommand(SetUserSql, _connection, _transaction);
                set.Parameters.Add(new NpgsqlParameter { Value = userId.ToString("D") });
                await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            await EndAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Attaches a module context to the active connection and transaction (it never owns them).</summary>
    public async Task EnlistAsync(DbContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_connection is null || _transaction is null)
        {
            throw new InvalidOperationException("Begin the control-plane transaction before enlisting a context.");
        }

        context.Database.SetDbConnection(_connection, contextOwnsConnection: false);
        await context.Database.UseTransactionAsync(_transaction, cancellationToken).ConfigureAwait(false);
    }

    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        if (_transaction is null)
        {
            throw new InvalidOperationException("No control-plane transaction is active.");
        }

        try
        {
            await _transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await EndAsync().ConfigureAwait(false);
        }
    }

    public async Task RollbackAsync()
    {
        if (_transaction is null)
        {
            return;
        }

        try
        {
            await _transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (NpgsqlException)
        {
            // The connection may already be broken; disposing it discards the transaction anyway.
        }
        finally
        {
            await EndAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await RollbackAsync().ConfigureAwait(false);

    private async Task EndAsync()
    {
        if (_transaction is not null)
        {
            await _transaction.DisposeAsync().ConfigureAwait(false);
            _transaction = null;
        }

        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }
    }
}

/// <summary>
/// Fail closed: a control-plane context may only run commands inside the active control-plane transaction (no
/// auto-commit statement, no command on a stale or foreign transaction).
/// </summary>
public sealed class ControlPlaneCommandGuard(Func<DbTransaction?> activeTransaction) : DbCommandInterceptor
{
    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Require(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Require(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Require(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Require(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Require(command);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Require(command);
        return ValueTask.FromResult(result);
    }

    private void Require(DbCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Transaction is null || !ReferenceEquals(command.Transaction, activeTransaction()))
        {
            throw new InvalidOperationException("Control-plane commands must run inside the active control-plane transaction (fail closed).");
        }
    }
}
