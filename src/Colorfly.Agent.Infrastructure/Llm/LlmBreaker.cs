using Colorfly.Agent.Core.Llm;

namespace Colorfly.Agent.Infrastructure.Llm;

/// <summary>
/// Stops calling a model service that does not work, so that runs fail at once instead of after their retries. After a
/// pause a single call finds out whether it works again.
/// </summary>
internal sealed class LlmBreaker(BreakerOptions options, TimeProvider time)
{
    /// <summary>Failures that lie further apart are not one outage.</summary>
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    private readonly Lock gate = new();
    private readonly Queue<DateTimeOffset> failures = new();
    private DateTimeOffset? openUntil;
    private bool isTrying;

    /// <summary>Null when no call may be made now. Anything else goes back to <see cref="Leave"/>.</summary>
    public Entry? TryEnter()
    {
        lock (gate)
        {
            if (openUntil is null)
            {
                return new(IsTrial: false);
            }

            if (isTrying || time.GetUtcNow() < openUntil)
            {
                return null;
            }

            isTrying = true;
            return new(IsTrial: true);
        }
    }

    /// <param name="entry">From <see cref="TryEnter"/>.</param>
    /// <param name="works">True when the service answered, false when it failed; null when the call says nothing about it.</param>
    /// <returns>True when this failure stops the calls.</returns>
    public bool Leave(Entry entry, bool? works)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (gate)
        {
            if (entry.IsTrial)
            {
                isTrying = false;
            }

            if (works == true)
            {
                failures.Clear();
                openUntil = null;
                return false;
            }

            if (works is null)
            {
                return false;
            }

            var now = time.GetUtcNow();
            failures.Enqueue(now);
            while (failures.Count > options.Failures || now - failures.Peek() > Window)
            {
                failures.Dequeue();
            }

            // A call that was under way when the breaker opened does not make the pause longer.
            if (!entry.IsTrial && (openUntil is not null || failures.Count < options.Failures))
            {
                return false;
            }

            openUntil = now.AddSeconds(options.OpenSeconds);
            return true;
        }
    }

    /// <param name="IsTrial">The one call after a pause.</param>
    public sealed record Entry(bool IsTrial);
}
