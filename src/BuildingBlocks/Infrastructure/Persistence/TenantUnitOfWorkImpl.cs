using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The tenant unit of work (ADR-014 F04 amendment A2, ADR-015 §6). One per DI scope. It opens <b>one</b>
/// physical connection from <see cref="RuntimeDataSource"/> and <b>one</b> transaction. Tenant DbContexts join
/// it explicitly through <see cref="EnlistAsync"/> (SetDbConnection + UseTransaction), and
/// <see cref="TenantScopeInterceptor"/> applies <c>app.workspace_id</c> on adoption (ADR-013 decision 4). Only this
/// type commits or rolls back; contexts never begin their own transaction while it is active.
/// </summary>
public sealed class TenantUnitOfWork(IServiceProvider services, IWorkspaceScope workspaceScope) : ITenantUnitOfWork, IAsyncDisposable
{
    private NpgsqlConnection? _connection;
    private RuntimeDataSource? _dataSource;
    private NpgsqlTransaction? _transaction;
    private readonly List<DbContext> _enlisted = [];

    public bool IsAvailable => true;

    public bool IsActive => _transaction is not null;

    public async Task BeginAsync(CancellationToken cancellationToken)
    {
        if (IsActive)
        {
            throw new InvalidOperationException("Tenant units of work must not be nested.");
        }

        if (!workspaceScope.HasWorkspace)
        {
            throw new InvalidOperationException("A tenant unit of work requires a verified workspace scope (fail closed).");
        }

        // Resolved on first use: constructing the unit of work (or a store depending on it) never touches configuration.
        var dataSource = (RuntimeDataSource)(services.GetService(typeof(RuntimeDataSource))
            ?? throw new InvalidOperationException("No runtime data source is registered."));
        _dataSource = dataSource;
        _connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _transaction = await _connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await DisposeConnectionAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Joins <paramref name="context"/> to this unit of work's connection and transaction. Idempotent per context.
    /// The context must not have opened its own connection or transaction.
    /// </summary>
    public async Task EnlistAsync(TenantDbContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_transaction is null || _connection is null)
        {
            throw new InvalidOperationException("No tenant unit of work is active.");
        }

        if (_enlisted.Contains(context))
        {
            return;
        }

        if (context.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("The context already has its own transaction; it cannot join the unit of work.");
        }

        context.Database.SetDbConnection(_connection, contextOwnsConnection: false);
        await context.Database.UseTransactionAsync(_transaction, cancellationToken).ConfigureAwait(false);
        _enlisted.Add(context);
    }

    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        var transaction = _transaction ?? throw new InvalidOperationException("No tenant unit of work is active.");
        try
        {
            // P1-E: request cancellation applies until the commit starts (then everything rolls back); a started commit
            // is never abandoned because the request was cancelled. A commit that fails still throws: its outcome may be
            // ambiguous (for example a connection lost after COMMIT was sent), so it is never reported as success.
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            await RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        await EndAsync().ConfigureAwait(false);
    }

    public async Task RollbackAsync(CancellationToken cancellationToken)
    {
        if (_transaction is { } transaction)
        {
            try
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // Already completed or the connection broke; the server discards the transaction either way.
            }
            catch (NpgsqlException)
            {
            }
        }

        await EndAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await RollbackAsync(CancellationToken.None).ConfigureAwait(false);

    private async Task EndAsync()
    {
        foreach (var context in _enlisted)
        {
            // Detach the shared transaction and give the context a fresh, unopened connection of its own, so a later
            // query in the same DI scope never touches the disposed shared connection (review L1).
            await context.Database.UseTransactionAsync(null).ConfigureAwait(false);
            if (_dataSource is not null)
            {
                context.Database.SetDbConnection(_dataSource.DataSource.CreateConnection(), contextOwnsConnection: true);
            }
        }

        _enlisted.Clear();
        if (_transaction is { } transaction)
        {
            _transaction = null;
            await transaction.DisposeAsync().ConfigureAwait(false);
        }

        await DisposeConnectionAsync().ConfigureAwait(false);
    }

    private async Task DisposeConnectionAsync()
    {
        if (_connection is { } connection)
        {
            _connection = null;
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>Locates the scope's unit of work from a context (EF's application service provider).</summary>
internal static class TenantUnitOfWorkAccess
{
    public static TenantUnitOfWork? ActiveFor(TenantDbContext context)
    {
        var services = context.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptions>()
            .FindExtension<Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension>()?.ApplicationServiceProvider;
        return services?.GetService(typeof(TenantUnitOfWork)) is TenantUnitOfWork { IsActive: true } unitOfWork ? unitOfWork : null;
    }
}
