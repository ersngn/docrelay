using System.Runtime.ExceptionServices;

namespace DocRelay.IntegrationTests.Database;

/// <summary>Test-class cleanup: disposes every created item in order, even when an earlier disposal fails.</summary>
internal static class TestCleanup
{
    /// <summary>
    /// A null item was never created (initialization stopped earlier) and is skipped. One failure is rethrown as is;
    /// several are reported together. xUnit reports a cleanup failure in addition to, never instead of, the test's
    /// own result.
    /// </summary>
    public static async ValueTask DisposeAllAsync(params IAsyncDisposable?[] items)
    {
        List<Exception>? failures = null;
        foreach (var item in items)
        {
            if (item is null)
            {
                continue;
            }

            try
            {
                await item.DisposeAsync();
            }
            catch (Exception failure)
            {
                (failures ??= []).Add(failure);
            }
        }

        if (failures is [var single])
        {
            ExceptionDispatchInfo.Throw(single);
        }

        if (failures is not null)
        {
            throw new AggregateException("Test cleanup failed.", failures);
        }
    }
}
