using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Scope;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Queries;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Scope;

/// <summary>
/// Reads from <c>ai.user_scope</c> which dealers and accounts a user may see (E15 §3.13). Everything that does not fit
/// exactly ends without a scope, and a view that cannot be read ends like a database that cannot be reached: never "all rows".
/// </summary>
internal sealed partial class ScopeResolver(
    TenantQueryRunner runner,
    IAuditLog audit,
    IOptions<ScopeOptions> options,
    TimeProvider time,
    ILogger<ScopeResolver> logger) : IScopeResolver
{
    private const string Sql =
        """
        SELECT user_code, role, dealer_code, mdd_code, is_accessory
        FROM ai.user_scope
        WHERE user_code = @user;
        """;

    /// <summary>The dealers of the mapping, to tell whether a user has all of them.</summary>
    private const string MappedSql =
        """
        SELECT COUNT_BIG(DISTINCT m.dealer_code)
        FROM ai.v_dealer_mapping AS m
        WHERE m.dealer_code IS NOT NULL;
        """;

    private const string Admin = "ADMIN";

    /// <summary>More rows than any user can have. Reaching it means the view is wrong, so nobody gets a scope from it.</summary>
    private const int MaxRows = 500_000;

    private const int MaxCached = 10_000;

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> AccessoryRoles = new(["ASM", "ABM", "ZM", "ZSM"], StringComparer.Ordinal);

    private readonly ConcurrentDictionary<CacheKey, Cached> cache = new();

    /// <summary>The reads that <see cref="Prepare"/> started and that have not ended yet.</summary>
    private readonly ConcurrentDictionary<CacheKey, Lazy<Task<ScopeResult?>>> preparing = new();

    private readonly ScopeOptions options = options.Value;

    public async Task<ScopeResult> ResolveAsync(TenantContext tenant, string userCode, string role, bool bypassCache, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentException.ThrowIfNullOrEmpty(userCode);
        ArgumentException.ThrowIfNullOrEmpty(role);
        // The list of the settings of the service, and that of the tenant kept with role-policy admins (DR-0234).
        var isListed = (options.AdminAllowList.TryGetValue(tenant.Identifier, out var admins) && admins.Contains(userCode, StringComparer.Ordinal))
            || tenant.Settings.AdminAllowList.Contains(userCode, StringComparer.Ordinal);
        if (role == Admin && !isListed)
        {
            return ScopeResult.Unresolved(await ReasonForUnlistedAdminAsync(tenant, userCode, ct));
        }

        // The generation changes when the tenant gets another database.
        var key = new CacheKey(tenant.TenantId, tenant.RegistryGeneration, userCode, role);
        if (!bypassCache && cache.TryGetValue(key, out var cached) && cached.Expires > time.GetUtcNow())
        {
            return ScopeResult.Resolved(cached.Scope);
        }

        if (!bypassCache && preparing.TryGetValue(key, out var prepared) && await prepared.Value.WaitAsync(ct) is { } early)
        {
            return early;
        }

        return await ReadAndKeepAsync(tenant, userCode, role, key, ct);
    }

    public void Prepare(TenantContext tenant, string userCode, string role)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        if (role == Admin || options.CacheSeconds == 0 || string.IsNullOrEmpty(userCode) || string.IsNullOrEmpty(role))
        {
            return; // an administrator is not read, and without a cache the read would be lost
        }

        var key = new CacheKey(tenant.TenantId, tenant.RegistryGeneration, userCode, role);
        if (cache.TryGetValue(key, out var cached) && cached.Expires > time.GetUtcNow())
        {
            return;
        }

        _ = preparing.GetOrAdd(key, _ => new(() => PrepareAsync(tenant, userCode, role, key))).Value;
    }

    /// <summary>Null when the database could not be read: then the run reads for itself and fails as it always has.</summary>
    private async Task<ScopeResult?> PrepareAsync(TenantContext tenant, string userCode, string role, CacheKey key)
    {
        await Task.Yield(); // back to the request at once
        try
        {
            return await ReadAndKeepAsync(tenant, userCode, role, key, CancellationToken.None);
        }
        catch (TenantDbUnavailableException)
        {
            return null;
        }
        finally
        {
            preparing.TryRemove(key, out _); // after Keep: a run that comes later finds the scope in the cache
        }
    }

    private async Task<ScopeResult> ReadAndKeepAsync(TenantContext tenant, string userCode, string role, CacheKey key, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        var result = role == Admin ? ScopeResult.Resolved(AllRows(userCode)) : Evaluate(await ReadAsync(tenant, userCode, ct), userCode, role);
        if (result.Scope is { All: false, DealerCodes.Count: > 0 } own && await MappedDealersAsync(tenant, ct) is { } mapped && own.DealerCodes.Count >= mapped)
        {
            result = ScopeResult.Resolved(own with { AllMappedDealers = true });
        }

        if (result.Scope is { } scope)
        {
            Keep(key, scope);
            await AuditAsync(tenant, scope, time.GetElapsedTime(started));
        }

        return result;
    }

    /// <summary>The scope from the rows of the user, or the reason why there is none (BR-SEC-E15-18, 19).</summary>
    private static ScopeResult Evaluate(IReadOnlyList<ScopeRow> rows, string userCode, string role)
    {
        if (rows.Count == 0)
        {
            return ScopeResult.Unresolved("no_row");
        }

        var own = rows.Where(row => row.Role == role).ToList();
        if (own.Count == 0)
        {
            return ScopeResult.Unresolved("role_mismatch");
        }

        var dealers = Codes(own.Where(row => !row.IsAccessory).Select(row => row.Dealer));
        var accounts = role is "MDD" or "SMD" ? Codes(own.Select(row => row.Account)) : [];
        var accessoryDealers = AccessoryRoles.Contains(role) ? Codes(own.Where(row => row.IsAccessory).Select(row => row.Dealer)) : dealers;
        if (dealers.Count + accounts.Count + accessoryDealers.Count == 0)
        {
            return ScopeResult.Unresolved("empty");
        }

        return ScopeResult.Resolved(new()
        {
            All = false,
            Role = role,
            UserCode = userCode,
            Node = role switch
            {
                "DEALER" => $"dealer {userCode}",
                _ => $"{role} area of {userCode}",
            },
            Fingerprint = FingerprintOf(role, userCode, dealers, accounts, accessoryDealers),
            DealerCodes = dealers,
            MddCodes = accounts,
            AccessoryDealerCodes = accessoryDealers,
        });
    }

    private static HierarchyScope AllRows(string userCode) => new()
    {
        All = true,
        Role = Admin,
        UserCode = userCode,
        Node = "all data incl. UnMapped",
        Fingerprint = FingerprintOf(Admin, userCode, ["*"], [], []),
    };

    private static List<string> Codes(IEnumerable<string?> codes) =>
        [.. codes.Where(code => !string.IsNullOrWhiteSpace(code)).Select(code => code!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private static string FingerprintOf(string role, string userCode, params IReadOnlyList<string>[] lists)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var text in lists.SelectMany(list => list.Prepend("\u0001")).Prepend(userCode).Prepend(role))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(text + "\u0000"));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Null when the count cannot be read: then nobody is taken to have every dealer.</summary>
    private async Task<long?> MappedDealersAsync(TenantContext tenant, CancellationToken ct)
    {
        try
        {
            var rows = await runner.ReadAsync(tenant, MappedSql, [], 1, ReadTimeout, ct);
            return rows is [[long count, ..]] && count > 0 ? count : null;
        }
        catch (Exception ex) when (ex is QueryFailedException or PermissionDeniedException or TenantDbUnavailableException)
        {
            return null;
        }
    }

    /// <summary>The read is only for the audit trail, so a failure does not matter.</summary>
    private async Task<string> ReasonForUnlistedAdminAsync(TenantContext tenant, string userCode, CancellationToken ct)
    {
        try
        {
            return (await ReadAsync(tenant, userCode, ct)).Count > 0 ? "role_mismatch" : "admin_not_allowed";
        }
        catch (TenantDbUnavailableException)
        {
            return "admin_not_allowed";
        }
    }

    /// <summary>
    /// The rows of exactly this code. The database may take codes as equal that differ in case; those belong to somebody else.
    /// </summary>
    private async Task<IReadOnlyList<ScopeRow>> ReadAsync(TenantContext tenant, string userCode, CancellationToken ct)
    {
        List<object?[]> rows;
        try
        {
            rows = await runner.ReadAsync(
                tenant, Sql, [new("@user", System.Data.SqlDbType.NVarChar, userCode) { Size = 64 }], MaxRows, ReadTimeout, ct);
        }
        catch (Exception ex) when (ex is QueryFailedException or PermissionDeniedException)
        {
            var failure = ex as QueryFailedException ?? ((PermissionDeniedException)ex).Failure;
            LogUnreadable(tenant.TenantId, QueryNames.Of(failure.Failure), failure.SqlError ?? 0);
            throw new TenantDbUnavailableException(TenantDbFailure.DbUnavailable, failure.SqlError ?? 0);
        }

        if (rows.Count >= MaxRows)
        {
            LogUnreadable(tenant.TenantId, "TOO_MANY_ROWS", 0);
            throw new TenantDbUnavailableException(TenantDbFailure.DbUnavailable);
        }

        return [.. rows.Select(row => new ScopeRow((row[0] as string)?.TrimEnd(' '), row[1] as string, row[2] as string, row[3] as string, row[4] is true))
            .Where(row => row.User == userCode)];
    }

    private void Keep(CacheKey key, HierarchyScope scope)
    {
        if (options.CacheSeconds == 0)
        {
            return;
        }

        var now = time.GetUtcNow();
        if (cache.Count >= MaxCached)
        {
            foreach (var (old, entry) in cache)
            {
                if (entry.Expires <= now)
                {
                    cache.TryRemove(old, out _);
                }
            }

            if (cache.Count >= MaxCached)
            {
                cache.Clear();
            }
        }

        cache[key] = new(scope, now.AddSeconds(options.CacheSeconds));
    }

    private async Task AuditAsync(TenantContext tenant, HierarchyScope scope, TimeSpan elapsed)
    {
        try
        {
            await audit.WriteEventAsync(
                new("security.scope_resolved", scope.UserCode, AuditOutcome.Succeeded)
                {
                    TenantId = tenant.TenantId,
                    Payload = new Dictionary<string, object?>
                    {
                        ["userCode"] = scope.UserCode,
                        ["role"] = scope.Role,
                        ["allRows"] = scope.All,
                        ["fingerprint"] = scope.Fingerprint,
                        ["dealerCount"] = scope.All ? null : scope.DealerCodes.Count,
                        ["ms"] = (long)elapsed.TotalMilliseconds,
                    },
                },
                CancellationToken.None);
        }
        catch (AuditWriteException ex)
        {
            LogAuditFailed(tenant.TenantId, ex.Message);
        }
    }

    [LoggerMessage(EventId = 6101, EventName = "scope.unreadable", Level = LogLevel.Error, Message = "The row scope of tenant {TenantId} cannot be read from ai.user_scope: {Kind}, SQL error {SqlError}")]
    private partial void LogUnreadable(Guid tenantId, string kind, int sqlError);

    [LoggerMessage(EventId = 6102, EventName = "scope.audit_failed", Level = LogLevel.Error, Message = "The resolved scope of a user of tenant {TenantId} is missing in the audit trail: {Error}")]
    private partial void LogAuditFailed(Guid tenantId, string error);

    private sealed record ScopeRow(string? User, string? Role, string? Dealer, string? Account, bool IsAccessory);

    private sealed record CacheKey(Guid TenantId, long RegistryGeneration, string UserCode, string Role);

    private sealed record Cached(HierarchyScope Scope, DateTimeOffset Expires);
}
