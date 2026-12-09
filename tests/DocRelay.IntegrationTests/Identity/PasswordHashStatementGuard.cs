using System.Data.Common;
using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// Suite-wide SQL guard (I02, ADR-015 A8.2; design note T18): every Identity context built by the integration hosts fails
/// a statement that mentions <c>password_hash</c> unless it is the pinned credential statement (RS-32) or the activation
/// UPDATE. An application-level check over the paths the suite exercises — the database grant itself cannot restrict
/// which statement reads the column.
/// </summary>
internal sealed class PasswordHashStatementGuard : DbCommandInterceptor
{
    public static void Install(IServiceCollection services) =>
        services.ConfigureDbContext<IdentityModuleDbContext>(static options => options.AddInterceptors(new PasswordHashStatementGuard()));

    public static bool IsAllowed(string sql) =>
        !sql.Contains("password_hash", StringComparison.OrdinalIgnoreCase)
        || sql.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
        || (sql.Contains("password_hash AS \"PasswordHash\"", StringComparison.Ordinal)
            && sql.Contains("FROM identity.users WHERE normalized_email =", StringComparison.Ordinal));

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) =>
        Check(command, result);

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Check(command, result));

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Check(command, result));

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Check(command, result));

    private static T Check<T>(DbCommand command, T result) => IsAllowed(command.CommandText)
        ? result
        : throw new InvalidOperationException("A statement other than the reviewed credential read mentions password_hash (I02 T18).");
}
