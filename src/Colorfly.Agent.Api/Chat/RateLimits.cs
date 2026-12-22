using System.Net;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Chat;

/// <param name="Name">Name of the limit in the audit trail and the metrics.</param>
/// <param name="RetryAfter">When it makes sense to try again (BR-API-E03-12).</param>
internal sealed record LimitHit(string Name, TimeSpan RetryAfter);

/// <summary>
/// Limits of the authenticated caller (BR-API-E03-10, BR-API-E03-11): run starts per minute and runs at the same time,
/// for the tenant and for the user, and other calls per minute for the user. In memory, for this instance ([DR-0103]).
/// A refused call is not counted.
/// </summary>
/// <remarks>
/// The user code is chosen by the app, so one tenant could send any number of them. Run starts are bounded by the limit
/// of the tenant; for the other calls the number of users counted separately is bounded.
/// </remarks>
internal sealed class RateLimits(IOptions<ChatApiOptions> options, TimeProvider time)
{
    private const int MaxRestUsersPerTenant = 1_000;

    /// <summary>Opens of signed links <c>/f/</c> per client address and minute (UC-EXP-04 E2, TC-EXP-035).</summary>
    private const int LinkOpensPerMinute = 30;

    /// <summary>Addresses counted separately; beyond them all others count together.</summary>
    private const int MaxLinkClients = 10_000;

    /// <summary>Never a valid user code: all users beyond the maximum count together.</summary>
    private const string OtherUsers = "";

    private static readonly TimeSpan RetryAfterBusy = TimeSpan.FromSeconds(5);

    private readonly Lock gate = new();
    private readonly LimitOptions defaults = options.Value.Limits;
    private readonly Dictionary<Guid, Tenant> tenants = [];
    private readonly Dictionary<IPAddress, SlidingWindow> linkClients = [];

    /// <summary>Takes a place for a new run. Dispose the slot when the run has ended.</summary>
    public (RunSlot? Slot, LimitHit? Hit) TryStartRun(TenantUserContext caller)
    {
        var limits = LimitsOf(caller.Tenant);
        lock (gate)
        {
            var tenant = TenantOf(caller.TenantId);
            tenant.RemoveIdleRunUsers();
            if (!tenant.RunUsers.TryGetValue(caller.UserId, out var user))
            {
                user = new Counter(time);
            }

            var hit = new[]
            {
                Wait("tenant_runs_per_minute", tenant.Runs.Starts.WaitFor(limits.TenantRunsPerMinute)),
                Wait("user_runs_per_minute", user.Starts.WaitFor(limits.UserRunsPerMinute)),
                Wait("tenant_concurrent_runs", tenant.Runs.Running >= limits.TenantConcurrentRuns ? RetryAfterBusy : null),
                Wait("user_concurrent_runs", user.Running >= limits.UserConcurrentRuns ? RetryAfterBusy : null),
            }.MaxBy(h => h?.RetryAfter);
            if (hit is not null)
            {
                return (null, hit);
            }

            tenant.RunUsers[caller.UserId] = user;
            tenant.Runs.Start();
            user.Start();
            return (new RunSlot(() => Release(tenant.Runs, user)), null);
        }
    }

    /// <summary>Counts a call that is not a run start. Null when it is allowed.</summary>
    public LimitHit? TryCall(TenantUserContext caller)
    {
        lock (gate)
        {
            var calls = TenantOf(caller.TenantId).RestUsers;
            var key = caller.UserId;
            if (!calls.ContainsKey(key) && calls.Count >= MaxRestUsersPerTenant)
            {
                foreach (var idle in calls.Where(c => c.Value.Count == 0).Select(c => c.Key).ToList())
                {
                    calls.Remove(idle);
                }

                key = calls.Count >= MaxRestUsersPerTenant ? OtherUsers : key;
            }

            if (!calls.TryGetValue(key, out var window))
            {
                calls.Add(key, window = new SlidingWindow(time));
            }

            if (Wait("user_calls_per_minute", window.WaitFor(defaults.RestCallsPerUserPerMinute)) is { } hit)
            {
                return hit;
            }

            window.Add();
            return null;
        }
    }

    /// <summary>
    /// Counts an upload of a voice clip (BR-VOX-E12-07): per user and per tenant within a minute, apart from the other
    /// limits. Null when it is allowed; a refused upload is not counted.
    /// </summary>
    public LimitHit? TryTranscribe(TenantUserContext caller, int perUser, int perTenant)
    {
        ArgumentNullException.ThrowIfNull(caller);
        lock (gate)
        {
            var tenant = TenantOf(caller.TenantId);
            var key = caller.UserId;
            if (!tenant.VoiceUsers.ContainsKey(key) && tenant.VoiceUsers.Count >= MaxRestUsersPerTenant)
            {
                foreach (var idle in tenant.VoiceUsers.Where(c => c.Value.Count == 0).Select(c => c.Key).ToList())
                {
                    tenant.VoiceUsers.Remove(idle);
                }

                key = tenant.VoiceUsers.Count >= MaxRestUsersPerTenant ? OtherUsers : key;
            }

            if (!tenant.VoiceUsers.TryGetValue(key, out var user))
            {
                tenant.VoiceUsers.Add(key, user = new SlidingWindow(time));
            }

            var hit = new[]
            {
                Wait("voice_user_per_minute", user.WaitFor(perUser)),
                Wait("voice_tenant_per_minute", tenant.Voice.WaitFor(perTenant)),
            }.MaxBy(h => h?.RetryAfter);
            if (hit is not null)
            {
                return hit;
            }

            user.Add();
            tenant.Voice.Add();
            return null;
        }
    }

    /// <summary>
    /// Counts an open of a signed link by one client address, valid or not: at most 30 a minute (UC-EXP-04 E2). Null when
    /// it is allowed; a refused open is not counted.
    /// </summary>
    public LimitHit? TryOpenLink(IPAddress client)
    {
        ArgumentNullException.ThrowIfNull(client);
        lock (gate)
        {
            var key = client;
            if (!linkClients.ContainsKey(key) && linkClients.Count >= MaxLinkClients)
            {
                foreach (var idle in linkClients.Where(c => c.Value.Count == 0).Select(c => c.Key).ToList())
                {
                    linkClients.Remove(idle);
                }

                key = linkClients.Count >= MaxLinkClients ? IPAddress.None : key;
            }

            if (!linkClients.TryGetValue(key, out var window))
            {
                linkClients.Add(key, window = new SlidingWindow(time));
            }

            if (Wait("link_opens_per_minute", window.WaitFor(LinkOpensPerMinute)) is { } hit)
            {
                return hit;
            }

            window.Add();
            return null;
        }
    }

    private static LimitHit? Wait(string name, TimeSpan? wait) => wait is { } time ? new(name, time) : null;

    // Only registered tenants get here, so this list cannot grow without end.
    private Tenant TenantOf(Guid tenantId)
    {
        if (!tenants.TryGetValue(tenantId, out var tenant))
        {
            tenants.Add(tenantId, tenant = new Tenant(time));
        }

        return tenant;
    }

    private void Release(Counter tenant, Counter user)
    {
        lock (gate)
        {
            tenant.Running--;
            user.Running--;
        }
    }

    // The registry gives every tenant without own limits the defaults of the specification (E02 §6.2), which must not
    // hide the limits set for this installation.
    private RateLimitSettings LimitsOf(TenantContext tenant)
    {
        var own = tenant.Settings.RateLimits;
        var standard = TenantSettings.Default.RateLimits;
        return new(
            own.TenantRunsPerMinute == standard.TenantRunsPerMinute ? defaults.TenantRunsPerMinute : own.TenantRunsPerMinute,
            own.TenantConcurrentRuns == standard.TenantConcurrentRuns ? defaults.TenantConcurrentRuns : own.TenantConcurrentRuns,
            own.UserRunsPerMinute == standard.UserRunsPerMinute ? defaults.UserRunsPerMinute : own.UserRunsPerMinute,
            own.UserConcurrentRuns == standard.UserConcurrentRuns ? defaults.UserConcurrentRuns : own.UserConcurrentRuns);
    }

    private sealed class Counter(TimeProvider time)
    {
        public SlidingWindow Starts { get; } = new(time);

        public int Running { get; set; }

        public void Start()
        {
            Starts.Add();
            Running++;
        }
    }

    private sealed class Tenant(TimeProvider time)
    {
        public Counter Runs { get; } = new(time);

        public Dictionary<string, Counter> RunUsers { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, SlidingWindow> RestUsers { get; } = new(StringComparer.Ordinal);

        public SlidingWindow Voice { get; } = new(time);

        public Dictionary<string, SlidingWindow> VoiceUsers { get; } = new(StringComparer.Ordinal);

        public void RemoveIdleRunUsers()
        {
            foreach (var idle in RunUsers.Where(u => u.Value is { Running: 0, Starts.Count: 0 }).Select(u => u.Key).ToList())
            {
                RunUsers.Remove(idle);
            }
        }
    }
}

/// <summary>The place of one run in the limits for runs at the same time.</summary>
internal sealed class RunSlot(Action release) : IDisposable
{
    private Action? release = release;

    public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
}
