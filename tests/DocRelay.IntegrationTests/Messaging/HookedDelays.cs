namespace DocRelay.IntegrationTests.Messaging;

/// <summary>The waits between recording tries; reading one runs the hook, exactly between two tries.</summary>
internal sealed class HookedDelays(int count, Action onRead) : IReadOnlyList<TimeSpan>
{
    public int Count => count;

    public TimeSpan this[int index]
    {
        get
        {
            onRead();
            return TimeSpan.Zero;
        }
    }

    public IEnumerator<TimeSpan> GetEnumerator() => Enumerable.Repeat(TimeSpan.Zero, count).GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
