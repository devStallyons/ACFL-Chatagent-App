namespace Colorfly.TestClient.Relay;

/// <summary>
/// Stops guessing. Every sign-in counts as an attempt before the password is checked, so guesses sent at the same
/// moment cannot pass the limit; a successful one gives its attempt back. Limits per window: <see cref="MaxFailures"/>
/// per account, and <see cref="MaxTenantFailures"/> per company, against one password tried on many accounts.
/// </summary>
internal sealed class LoginThrottle(TimeProvider time)
{
    public const int MaxFailures = 5;

    public const int MaxTenantFailures = 30;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _attempts = new(StringComparer.Ordinal);

    /// <summary>Counts an attempt, or answers false without counting when the account or the company is blocked.</summary>
    public bool TryStart(string tenantKey, string email)
    {
        lock (_gate)
        {
            var account = Attempts(AccountKey(tenantKey, email));
            var tenant = Attempts(TenantKey(tenantKey));
            if (account.Count >= MaxFailures || tenant.Count >= MaxTenantFailures)
            {
                if (account.Count == 0)
                {
                    _attempts.Remove(AccountKey(tenantKey, email)); // made just now: refused guesses keep no memory
                }

                return false;
            }

            var now = time.GetUtcNow();
            account.Enqueue(now);
            tenant.Enqueue(now);
            return true;
        }
    }

    /// <summary>The right password: the account starts afresh and its attempt no longer counts for the company.</summary>
    public void Succeeded(string tenantKey, string email)
    {
        lock (_gate)
        {
            _attempts.Remove(AccountKey(tenantKey, email));
            var tenant = Attempts(TenantKey(tenantKey));
            if (tenant.Count > 0)
            {
                // The newest attempt goes; which one does not matter for a count.
                var kept = tenant.ToArray()[..^1];
                tenant.Clear();
                foreach (var at in kept)
                {
                    tenant.Enqueue(at);
                }
            }
        }
    }

    private static string AccountKey(string tenantKey, string email) => tenantKey + "|" + email.ToUpperInvariant();

    private static string TenantKey(string tenantKey) => tenantKey + "|*";

    // Called under _gate.
    private Queue<DateTimeOffset> Attempts(string key)
    {
        if (!_attempts.TryGetValue(key, out var list))
        {
            list = new Queue<DateTimeOffset>();
            _attempts[key] = list;
        }

        var oldest = time.GetUtcNow() - Window;
        while (list.TryPeek(out var at) && at <= oldest)
        {
            list.Dequeue();
        }

        return list;
    }
}
