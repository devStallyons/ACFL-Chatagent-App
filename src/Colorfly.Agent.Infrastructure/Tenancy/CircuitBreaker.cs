using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>
/// Breaker of one tenant (BR-TEN-E02-17): consecutive failures open it, after a pause a single trial decides. Each
/// attempt gets a permit; a result counts only as long as the state has not changed since the permit was given, so a
/// late result of an old attempt changes nothing.
/// </summary>
internal sealed class CircuitBreaker(int failureThreshold, TimeSpan openTime, TimeProvider time)
{
    private readonly Lock gate = new();
    private BreakerState state;
    private int failures;
    private long openedAt;
    private int epoch;

    public BreakerState State
    {
        get
        {
            lock (gate)
            {
                return state;
            }
        }
    }

    /// <summary>A permit for one attempt, or null when the attempt must not be made.</summary>
    public int? TryEnter()
    {
        lock (gate)
        {
            if (state == BreakerState.HalfOpen || (state == BreakerState.Open && time.GetElapsedTime(openedAt) < openTime))
            {
                return null;
            }

            if (state == BreakerState.Open)
            {
                ChangeTo(BreakerState.HalfOpen);
            }

            return epoch;
        }
    }

    /// <summary>The attempt connected. Gives the permit under which a later failure of the connection is reported.</summary>
    public (int Permit, bool Closed) Succeeded(int permit)
    {
        lock (gate)
        {
            if (permit != epoch)
            {
                return (permit, false);
            }

            failures = 0;
            var closed = state == BreakerState.HalfOpen;
            if (closed)
            {
                ChangeTo(BreakerState.Closed);
            }

            return (epoch, closed);
        }
    }

    /// <summary>The attempt failed, or a connection broke.</summary>
    /// <returns>The number of consecutive failures when this one opened the breaker, else null.</returns>
    public int? Failed(int permit, bool openAtOnce = false)
    {
        lock (gate)
        {
            if (permit != epoch)
            {
                return null;
            }

            failures++;
            if (state == BreakerState.Closed && failures < failureThreshold && !openAtOnce)
            {
                return null;
            }

            openedAt = time.GetTimestamp();
            ChangeTo(BreakerState.Open);
            return failures;
        }
    }

    /// <summary>The attempt ended without saying anything about the database. A trial may be repeated at once.</summary>
    public void Abandoned(int permit)
    {
        lock (gate)
        {
            if (permit == epoch && state == BreakerState.HalfOpen)
            {
                ChangeTo(BreakerState.Open); // openedAt is unchanged, so the next attempt is a trial again
            }
        }
    }

    /// <summary>Closes the breaker. False when it was closed already.</summary>
    public bool Reset()
    {
        lock (gate)
        {
            failures = 0;
            var wasClosed = state == BreakerState.Closed;
            ChangeTo(BreakerState.Closed);
            return !wasClosed;
        }
    }

    private void ChangeTo(BreakerState next)
    {
        state = next;
        epoch++;
    }
}
