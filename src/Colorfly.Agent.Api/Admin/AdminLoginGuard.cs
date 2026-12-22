using System.Net;
using System.Net.Sockets;
using Colorfly.Agent.Api.Chat;
using Colorfly.Agent.Infrastructure.Admin;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Admin;

/// <summary>
/// Blocks an IP for <c>Admin:BlockMinutes</c> once it reaches <c>Admin:FailedAuthPerMinute</c> failed admin
/// authentications within a minute (E14 §3.1 E3): with 5, the 6th request gets 429, even with a valid key (TC-ADM-004).
/// In memory, for this instance; separate from the block of the <c>/v1</c> API.
/// </summary>
internal sealed class AdminLoginGuard(IOptions<AdminOptions> options, TimeProvider time)
{
    private const int MaxAddresses = 10_000;

    private readonly Lock gate = new();
    private readonly Dictionary<IPAddress, Source> sources = [];
    private readonly int maxFailures = options.Value.FailedAuthPerMinute;
    private readonly TimeSpan blockTime = TimeSpan.FromMinutes(options.Value.BlockMinutes);

    /// <summary>How long the address is still blocked; null when it is not.</summary>
    public TimeSpan? BlockedFor(IPAddress address)
    {
        lock (gate)
        {
            return sources.TryGetValue(KeyOf(address), out var source) ? Remaining(source) : null;
        }
    }

    /// <summary>Counts a failure. True, with the end of the block, when this failure starts a block.</summary>
    public bool ReportFailure(IPAddress address, out DateTimeOffset until)
    {
        until = default;
        var key = KeyOf(address);
        lock (gate)
        {
            if (!sources.TryGetValue(key, out var source))
            {
                if (sources.Count >= MaxAddresses)
                {
                    Forget();
                }

                source = new Source(new SlidingWindow(time));
                sources.Add(key, source);
            }

            if (Remaining(source) is not null)
            {
                return false;
            }

            source.Failures.Add();
            if (source.Failures.Count < maxFailures)
            {
                return false;
            }

            source.BlockedAt = time.GetTimestamp();
            source.Failures = new SlidingWindow(time);
            until = time.GetUtcNow() + blockTime;
            return true;
        }
    }

    // As for /v1: whoever has an IPv6 address usually has the whole /64.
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

    private TimeSpan? Remaining(Source source)
    {
        if (source.BlockedAt is not { } since)
        {
            return null;
        }

        var remaining = blockTime - time.GetElapsedTime(since);
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    private void Forget()
    {
        foreach (var key in sources.Where(s => Remaining(s.Value) is null && s.Value.Failures.Count == 0).Select(s => s.Key).ToList())
        {
            sources.Remove(key);
        }

        if (sources.Count >= MaxAddresses)
        {
            sources.Remove(sources.Keys.First()); // only under an attack from very many addresses
        }
    }

    private sealed class Source(SlidingWindow failures)
    {
        public SlidingWindow Failures { get; set; } = failures;

        public long? BlockedAt { get; set; }
    }
}
