using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.IntegrationTests.Database;

/// <summary>Short limits for timeout tests (P1-D.2): the pinned values, with the ones a test shortens.</summary>
internal static class TestLimits
{
    public static DataSourceLimits With(
        double? statement = null, double? idle = null, double? transaction = null, int? command = null, int? commit = null,
        double? cancellation = null, int? connect = null, int pool = 1)
    {
        var pinned = DataSourceLimits.Pinned(pool);
        return new DataSourceLimits(
            statement is { } s ? TimeSpan.FromSeconds(s) : pinned.StatementTimeout,
            idle is { } i ? TimeSpan.FromSeconds(i) : pinned.IdleInTransactionTimeout,
            transaction is { } x ? TimeSpan.FromSeconds(x) : pinned.TransactionTimeout,
            command is { } c ? TimeSpan.FromSeconds(c) : pinned.CommandTimeout,
            commit is { } cc ? TimeSpan.FromSeconds(cc) : pinned.CommitTimeout,
            cancellation is { } k ? TimeSpan.FromSeconds(k) : pinned.CancellationTimeout,
            connect is { } w ? TimeSpan.FromSeconds(w) : pinned.ConnectTimeout,
            pool);
    }
}
