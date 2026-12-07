namespace DocRelay.IntegrationTests.Database;

/// <summary>EF Core wraps provider failures in several ways; assertions look at the whole chain of inner exceptions.</summary>
internal static class ExceptionChain
{
    /// <summary>The first exception of this type in the chain, or null.</summary>
    public static T? Find<T>(Exception? error)
        where T : Exception
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is T found)
            {
                return found;
            }
        }

        return null;
    }
}
