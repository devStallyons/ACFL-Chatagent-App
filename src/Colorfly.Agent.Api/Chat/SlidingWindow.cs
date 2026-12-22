namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// Counts what happened within the last minute. Not thread-safe. It holds one time stamp per counted event, so the owner
/// must not count more than its limit.
/// </summary>
internal sealed class SlidingWindow(TimeProvider time)
{
    private static readonly TimeSpan Length = TimeSpan.FromMinutes(1);

    private readonly Queue<long> events = new();

    public int Count
    {
        get
        {
            RemoveOld();
            return events.Count;
        }
    }

    public void Add() => events.Enqueue(time.GetTimestamp());

    /// <summary>How long until there are fewer than <paramref name="limit"/> events; null when that is the case now.</summary>
    public TimeSpan? WaitFor(int limit)
    {
        var count = Count;
        return count < limit ? null : Length - time.GetElapsedTime(events.ElementAt(count - limit));
    }

    private void RemoveOld()
    {
        while (events.TryPeek(out var oldest) && time.GetElapsedTime(oldest) >= Length)
        {
            events.Dequeue();
        }
    }
}
