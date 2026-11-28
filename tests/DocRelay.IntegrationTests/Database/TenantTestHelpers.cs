using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DocRelay.IntegrationTests.Database;

internal static class TenantTestHelpers
{
    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Production path: new DI scope, enter verified workspace, one scoped transaction.</summary>
    public static async Task<T> InScopeAsync<T>(ServiceProvider services, Guid workspaceId, Func<ProbeDbContext, CancellationToken, Task<T>> work)
    {
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(workspaceId);
        var db = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        return await db.ExecuteInTenantTransactionAsync(ct => work(db, ct), Ct);
    }

    public static Task InScopeAsync(ServiceProvider services, Guid workspaceId, Func<ProbeDbContext, CancellationToken, Task> work) =>
        InScopeAsync(services, workspaceId, async (db, ct) =>
        {
            await work(db, ct);
            return true;
        });

    /// <summary>Creates a registry row and parents for a fresh synthetic workspace; returns the parent ids.</summary>
    public static async Task<Guid[]> SeedWorkspaceAsync(ServiceProvider services, Guid workspaceId, int parents = 2)
    {
        var ids = Enumerable.Range(0, parents).Select(_ => Guid.CreateVersion7()).ToArray();
        await InScopeAsync(services, workspaceId, (db, _) =>
        {
            db.Workspaces.Add(new ProbeWorkspace { Id = workspaceId, Name = "synthetic" });
            foreach (var id in ids)
            {
                db.Parents.Add(new ProbeParent { Id = id, WorkspaceId = workspaceId, Name = "synthetic parent" });
            }

            return Task.CompletedTask;
        });
        return ids;
    }

    /// <summary>
    /// Raw ADO.NET command on the context's current scoped transaction. It bypasses EF entirely (no query
    /// filter, no command interceptor), so only PostgreSQL RLS stands between it and other tenants' rows.
    /// </summary>
    public static NpgsqlCommand Raw(ProbeDbContext db, string sql, params object[] parameters)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)(db.Database.CurrentTransaction?.GetDbTransaction()
            ?? throw new InvalidOperationException("Raw probe commands must run inside the scoped transaction."));
#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        foreach (var value in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return command;
    }

    public static async Task<long> CountAsync(NpgsqlCommand command)
    {
        await using (command)
        {
            return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    public static async Task<PostgresException> ThrowsPostgresAsync(Func<Task> action)
    {
        var exception = await Record.ExceptionAsync(action);
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is PostgresException pg)
            {
                return pg;
            }
        }

        throw new Xunit.Sdk.XunitException($"Expected a PostgresException, got: {exception?.GetType().Name ?? "no exception"} {exception?.Message}");
    }

    public static async Task<Exception> ThrowsWithMessageAsync(Func<Task> action, string fragment)
    {
        var exception = await Record.ExceptionAsync(action)
            ?? throw new Xunit.Sdk.XunitException($"Expected an exception containing '{fragment}', but none was thrown.");
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e.Message.Contains(fragment, StringComparison.Ordinal))
            {
                return e;
            }
        }

        throw new Xunit.Sdk.XunitException($"Exception chain did not contain '{fragment}': {exception}");
    }
}
