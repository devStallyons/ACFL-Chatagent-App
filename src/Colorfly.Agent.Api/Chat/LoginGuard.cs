using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// Blocks an IP after too many failed logins (BR-API-E03-13). In memory, for this instance. It remembers a limited number
/// of addresses and forgets the one whose last failure is the longest ago.
/// </summary>
internal sealed class LoginGuard(IOptions<ChatApiOptions> options, TimeProvider time)
{
    private const int MaxAddresses = 50_000;

    private readonly Lock gate = new();
    private readonly Dictionary<IPAddress, LinkedListNode<Source>> sources = [];
    private readonly LinkedList<Source> byLastFailure = [];
    private readonly int maxFailures = options.Value.AuthFailure.MaxPerMinutePerIp;
    private readonly TimeSpan blockTime = TimeSpan.FromMinutes(options.Value.AuthFailure.BlockMinutes);

    /// <summary>How long the address is still blocked; null when it is not.</summary>
    public TimeSpan? BlockedFor(IPAddress address)
    {
        lock (gate)
        {
            return sources.TryGetValue(KeyOf(address), out var node) ? RemainingBlock(node.Value) : null;
        }
    }

    /// <summary>Counts a failed login. True when this failure blocks the address.</summary>
    public bool ReportFailure(IPAddress address, [NotNullWhen(true)] out LoginBlock? block)
    {
        block = null;
        var key = KeyOf(address);
        lock (gate)
        {
            if (!sources.TryGetValue(key, out var node))
            {
                node = new(new(key, new SlidingWindow(time)));
                sources.Add(key, node);
            }
            else
            {
                byLastFailure.Remove(node);
            }

            byLastFailure.AddLast(node);
            RemoveForgotten();

            var source = node.Value;
            if (RemainingBlock(source) is not null)
            {
                return false; // was on its way when the block began
            }

            source.Failures.Add();
            var failures = source.Failures.Count;
            if (failures <= maxFailures)
            {
                return false;
            }

            source.BlockedAt = time.GetTimestamp();
            source.Failures = new SlidingWindow(time);
            block = new(failures, time.GetUtcNow() + blockTime);
            return true;
        }
    }

    // Whoever has an IPv6 address usually has the whole /64 and could take a new one for every attempt.
    private static IPAddress KeyOf(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address;
        }

        var bytes = address.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return new IPAddress(bytes);
    }

    private TimeSpan? RemainingBlock(Source source)
    {
        if (source.BlockedAt is not { } since)
        {
            return null;
        }

        var remaining = blockTime - time.GetElapsedTime(since);
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    private void RemoveForgotten()
    {
        while (byLastFailure.First is { } oldest
               && (sources.Count > MaxAddresses || (RemainingBlock(oldest.Value) is null && oldest.Value.Failures.Count == 0 && oldest.Next is not null)))
        {
            byLastFailure.RemoveFirst();
            sources.Remove(oldest.Value.Key);
        }
    }

    private sealed class Source(IPAddress key, SlidingWindow failures)
    {
        public IPAddress Key { get; } = key;

        public SlidingWindow Failures { get; set; } = failures;

        public long? BlockedAt { get; set; }
    }
}

/// <param name="Failures">Failed logins within the last minute.</param>
/// <param name="Until">End of the block.</param>
internal sealed record LoginBlock(int Failures, DateTimeOffset Until);
