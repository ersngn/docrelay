using System.Data.Common;
using DocRelay.BuildingBlocks.Application.Transactions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.ControlPlane;

/// <summary>
/// The control-plane transaction executor (ADR-015 §2; replaces the hand-written unit-of-work calls of I01-T01). One
/// <c>docrelay_control</c> connection and transaction per <see cref="ExecuteAsync{T}"/> call. When it starts:
/// <c>set_config('app.user_id', …, true)</c> for a scoped transaction (the only writer of that setting), then every
/// registered control-plane context joins it (without EF's automatic savepoints). Staged EF changes are flushed before
/// commit. When it ends, whatever the
/// outcome: transaction detached, change trackers cleared, contexts given a fresh unopened connection, the shared
/// connection disposed (pooled connections reset with DISCARD ALL). Commands outside the active transaction are
/// rejected by <see cref="ControlPlaneCommandGuard"/>.
/// </summary>
public sealed class ControlPlaneTransaction(ControlPlaneDataSource dataSource, IEnumerable<IControlPlaneContext> contexts)
    : IControlPlaneTransaction, IAsyncDisposable
{
    private const string SetUserSql = "SELECT set_config('app.user_id', $1, true)";

    private NpgsqlConnection? _connection;
    private NpgsqlTransaction? _transaction;
    private Guid? _scopeUser;

    internal DbTransaction? Current => _transaction;

    public async Task<T> ExecuteAsync<T>(
        ControlPlaneTransactionOptions options, Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(work);
        if (_transaction is not null || _connection is not null)
        {
            throw new InvalidOperationException("A control-plane transaction is already active in this scope; transactions do not nest.");
        }

        if (options.UserId is { } user)
        {
            if (_scopeUser is { } previous && previous != user)
            {
                throw new InvalidOperationException("This scope already acted for another account; the control-plane user never switches.");
            }

            _scopeUser = user;
        }

        var enlisted = contexts.Select(static c => c.Context).ToList();
        try
        {
            await BeginAsync(options.UserId, cancellationToken).ConfigureAwait(false);
            foreach (var context in enlisted)
            {
                await EnlistAsync(context, cancellationToken).ConfigureAwait(false);
            }

            var outcome = await work(cancellationToken).ConfigureAwait(false);
            if (outcome.Commits)
            {
                foreach (var context in enlisted.Where(static c => c.ChangeTracker.HasChanges()))
                {
                    await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                await _transaction!.CommitAsync(CancellationToken.None).ConfigureAwait(false); // never abandon a started commit
            }
            else
            {
                await RollbackAsync().ConfigureAwait(false);
            }

            return outcome.Value;
        }
        catch
        {
            await RollbackAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            await EndAsync(enlisted).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await RollbackAsync().ConfigureAwait(false);
        await EndAsync([]).ConfigureAwait(false);
    }

    private async Task BeginAsync(Guid? userId, CancellationToken cancellationToken)
    {
        _connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        _transaction = await _connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (userId is { } id)
        {
            await using var set = new NpgsqlCommand(SetUserSql, _connection, _transaction);
            set.Parameters.Add(new NpgsqlParameter { Value = id.ToString("D") });
            await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EnlistAsync(DbContext context, CancellationToken cancellationToken)
    {
        if (context.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("The context already has its own transaction; it cannot join the control-plane transaction.");
        }

        context.Database.SetDbConnection(_connection, contextOwnsConnection: false);
        await context.Database.UseTransactionAsync(_transaction, cancellationToken).ConfigureAwait(false);
        // The executor owns the transaction and rolls all of it back on any failure: no per-SaveChanges savepoints (they
        // cost two extra round trips per flush and would keep a failed statement's transaction usable).
        context.Database.AutoSavepointsEnabled = false;
    }

    private async Task RollbackAsync()
    {
        if (_transaction is null)
        {
            return;
        }

        try
        {
            await _transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
        {
            // Already completed, or the connection broke: the server discards the transaction either way.
        }
    }

    private async Task EndAsync(IReadOnlyList<DbContext> enlisted)
    {
        foreach (var context in enlisted)
        {
            context.ChangeTracker.Clear();
            if (context.Database.CurrentTransaction is not null)
            {
                await context.Database.UseTransactionAsync(null).ConfigureAwait(false);
            }

            // Never keep a reference to the disposed shared connection (the guard rejects any command until the next
            // transaction enlists the context again).
            context.Database.SetDbConnection(dataSource.DataSource.CreateConnection(), contextOwnsConnection: true);
        }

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
