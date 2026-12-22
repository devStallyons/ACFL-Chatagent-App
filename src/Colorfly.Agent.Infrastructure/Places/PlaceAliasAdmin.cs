using System.Data;
using System.Globalization;
using System.Text.Json;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Places;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Queries;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Places;

/// <summary>Checks the place names against the data of the tenant, stores and audits them (E06 §3.9).</summary>
internal sealed class PlaceAliasAdmin(
    PlaceAliasStore store, TenantQueryRunner runner, IAuditLog audit, TimeProvider time, IOptions<PlaceAliasOptions> options) : IPlaceAliasAdmin
{
    private const string InsertSql =
        """
        INSERT INTO app.place_alias
            (alias_id, tenant_id, alias, alias_norm, language, target_type, target_code, label, created_by, updated_by, created_at, updated_at)
        VALUES (@id, @tenant, @alias, @norm, @language, @type, @code, @label, @by, @by, @now, @now);
        """;

    private const string UpdateSql =
        """
        UPDATE app.place_alias
        SET alias = @alias, alias_norm = @norm, language = @language, target_type = @type, target_code = @code, label = @label,
            updated_by = @by, updated_at = @now
        WHERE tenant_id = @tenant AND alias_id = @id;
        """;

    private const string DeleteSql = "DELETE FROM app.place_alias WHERE tenant_id = @tenant AND alias_id = @id;";

    // The codes of the file against those of the data, and back with the spelling of the data.
    private const string BranchSql =
        """
        SELECT c.code, MIN(d.sh_code)
        FROM OPENJSON(@codes) WITH (code nvarchar(40) '$') AS c
        JOIN ai.v_dealer_mapping AS d ON d.sh_code = c.code
        GROUP BY c.code;
        """;

    // A prefix has only letters and digits, so it needs no escape.
    private const string PrefixSql =
        """
        SELECT c.code, c.code
        FROM OPENJSON(@codes) WITH (code nvarchar(40) '$') AS c
        WHERE EXISTS (SELECT 1 FROM ai.v_dealer_mapping AS d WHERE d.dealer_code LIKE c.code + N'%');
        """;

    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);

    private readonly PlaceAliasOptions options = options.Value;

    public Task<IReadOnlyList<PlaceAlias>> ListAsync(TenantContext tenant, CancellationToken ct) =>
        TranslateAsync(() => store.ReadAllAsync(tenant.TenantId, ct));

    public Task<PlaceAlias> AddAsync(TenantContext tenant, PlaceAliasInput input, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        CheckActor(actor);
        var row = await CheckAsync(tenant, input, Guid.CreateVersion7(), ct);
        var now = Stored(time.GetUtcNow());
        return await store.ChangeAsync(
            tenant.TenantId,
            actor.Name,
            now,
            async (all, run) =>
            {
                RequireFree(all, row);
                if (all.Count >= options.MaxPerTenant)
                {
                    throw TooMany();
                }

                await run(InsertSql, row);
                await AuditAsync(tenant, actor, "created", row);
                return row with { UpdatedBy = actor.Name, UpdatedAt = now };
            },
            ct);
    });

    public Task<PlaceAlias> UpdateAsync(TenantContext tenant, Guid id, PlaceAliasInput change, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        CheckActor(actor);
        var before = Find(await store.ReadAllAsync(tenant.TenantId, ct), id);
        var row = await CheckAsync(
            tenant,
            new()
            {
                Alias = change.Alias ?? before.Alias,
                Language = change.Language ?? before.Language,
                TargetType = change.TargetType ?? before.TargetType,
                TargetCode = change.TargetCode ?? before.TargetCode,
                Label = change.Label ?? before.Label,
            },
            id,
            ct);
        var now = Stored(time.GetUtcNow());
        return await store.ChangeAsync(
            tenant.TenantId,
            actor.Name,
            now,
            async (all, run) =>
            {
                if (Find(all, id) != before)
                {
                    throw new TenantAdminException(TenantAdminError.Conflict, "The name was changed by somebody else meanwhile. Try again.");
                }

                RequireFree(all, row);
                await run(UpdateSql, row);
                await AuditAsync(tenant, actor, "updated", row);
                return row with { UpdatedBy = actor.Name, UpdatedAt = now };
            },
            ct);
    });

    public Task DeleteAsync(TenantContext tenant, Guid id, Actor actor, CancellationToken ct) => TranslateAsync(() =>
    {
        CheckActor(actor);
        return store.ChangeAsync(
            tenant.TenantId,
            actor.Name,
            time.GetUtcNow(),
            async (all, run) =>
            {
                var row = Find(all, id);
                await run(DeleteSql, row);
                await AuditAsync(tenant, actor, "deleted", row);
                return row;
            },
            ct);
    });

    public Task<PlaceAliasImport> ImportAsync(TenantContext tenant, string csv, bool dryRun, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        CheckActor(actor);
        IReadOnlyList<(int Line, PlaceAliasInput? Input, string? Problem)> lines;
        try
        {
            lines = PlaceAliasCsv.Read(csv);
        }
        catch (FormatException ex)
        {
            throw Invalid("file", ex.Message);
        }

        if (lines.Count > options.MaxPerTenant)
        {
            throw TooMany();
        }

        var rejected = new List<RejectedAlias>();
        var rows = new List<(int Line, PlaceAlias Alias)>();
        foreach (var (line, input, problem) in lines)
        {
            if (input is null)
            {
                rejected.Add(new(line, problem!));
                continue;
            }

            var (alias, errors) = PlaceAliasRules.Check(input, Guid.CreateVersion7());
            if (errors.Count > 0)
            {
                rejected.Add(new(line, string.Join("; ", errors.Select(error => $"{error.Field} {error.Message}"))));
            }
            else
            {
                rows.Add((line, alias));
            }
        }

        var known = await FindTargetsAsync(tenant, rows.Select(row => row.Alias), ct);
        var accepted = new List<(int Line, PlaceAlias Alias)>();
        foreach (var (line, alias) in rows)
        {
            if (known.TryGetValue(TargetOf(alias), out var code))
            {
                accepted.Add((line, alias with { TargetCode = code }));
            }
            else
            {
                rejected.Add(new(line, $"targetCode {PlaceAliasRules.UnknownTarget}"));
            }
        }

        if (dryRun)
        {
            return Report(await store.ReadAllAsync(tenant.TenantId, ct));
        }

        return await store.ChangeAsync(
            tenant.TenantId,
            actor.Name,
            time.GetUtcNow(),
            async (all, run) =>
            {
                var report = Report(all);
                if (report.Rejected.Count > 0 || accepted.Count == 0)
                {
                    return report;
                }

                foreach (var (_, alias) in accepted)
                {
                    await run(InsertSql, alias);
                }

                await AuditAsync(tenant, actor, "imported", null, accepted.Count);
                return report with { Stored = accepted.Count };
            },
            ct);

        // Does not change the lists: after a deadlock the transaction runs again.
        PlaceAliasImport Report(IReadOnlyList<PlaceAlias> all)
        {
            var used = all.Select(PlaceAliasRules.KeyOf).ToHashSet();
            var duplicates = accepted.Where(row => !used.Add(PlaceAliasRules.KeyOf(row.Alias))).Select(row => new RejectedAlias(row.Line, $"alias {PlaceAliasRules.Duplicate}")).ToList();
            var count = accepted.Count - duplicates.Count;
            if (all.Count + count > options.MaxPerTenant)
            {
                throw TooMany();
            }

            return new(count, [.. rejected.Concat(duplicates).OrderBy(row => row.Line)], 0);
        }
    });

    private async Task<PlaceAlias> CheckAsync(TenantContext tenant, PlaceAliasInput input, Guid id, CancellationToken ct)
    {
        var (alias, errors) = PlaceAliasRules.Check(input, id);
        if (errors.Count > 0)
        {
            throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = errors };
        }

        return (await FindTargetsAsync(tenant, [alias], ct)).TryGetValue(TargetOf(alias), out var code)
            ? alias with { TargetCode = code }
            : throw Invalid("targetCode", PlaceAliasRules.UnknownTarget);
    }

    /// <summary>The targets that the data has, with the code as it is written there. The views have no state, so none is found.</summary>
    private async Task<Dictionary<(string Type, string Code), string>> FindTargetsAsync(TenantContext tenant, IEnumerable<PlaceAlias> aliases, CancellationToken ct)
    {
        var found = new Dictionary<(string, string), string>();
        foreach (var group in aliases.GroupBy(alias => alias.TargetType))
        {
            var sql = group.Key switch
            {
                PlaceTargets.Branch => BranchSql,
                PlaceTargets.DealerPrefix => PrefixSql,
                _ => null,
            };
            if (sql is null)
            {
                continue;
            }

            var codes = group.Select(alias => alias.TargetCode).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var rows = await runner.ReadAsync(
                tenant, sql, [new("@codes", SqlDbType.NVarChar, JsonSerializer.Serialize(codes)) { Size = -1 }], codes.Count, CheckTimeout, ct);
            foreach (var row in rows)
            {
                found[(group.Key, ((string)row[0]!).ToUpperInvariant())] = (string)row[1]!;
            }
        }

        return found;
    }

    private Task<string> AuditAsync(TenantContext tenant, Actor actor, string action, PlaceAlias? alias, int count = 1)
    {
        var payload = new Dictionary<string, object?>
        {
            ["actorType"] = actor.Type switch { ActorType.Cli => "cli", ActorType.AdminApi => "adminApi", _ => "system" },
            ["osUser"] = actor.OsUser,
            ["identifier"] = tenant.Identifier,
            ["action"] = action,
            ["count"] = count,
        };
        if (alias is not null)
        {
            payload["aliasId"] = alias.Id;
            payload["alias"] = alias.Alias;
            payload["target"] = $"{alias.TargetType}:{alias.TargetCode}";
        }

        // Not cancelled: the event would stay in the audit trail without its change.
        return audit.WriteEventAsync(new("catalogue.alias_changed", actor.Name, AuditOutcome.Succeeded) { TenantId = tenant.TenantId, Payload = payload }, CancellationToken.None);
    }

    private static async Task<T> TranslateAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (AuditWriteException ex)
        {
            throw new TenantAdminException(TenantAdminError.AuditUnavailable, ex.Message);
        }
        catch (RunStoreException ex)
        {
            throw new TenantAdminException(TenantAdminError.RegistryUnavailable, ex.Message);
        }
        catch (QueryFailedException ex)
        {
            throw new TenantAdminException(TenantAdminError.TestFailed, $"The codes could not be checked: {ex.Message}");
        }
    }

    private static void CheckActor(Actor actor)
    {
        var rules = new TenantRules();
        rules.Actor(actor);
        rules.ThrowIfInvalid();
    }

    private static PlaceAlias Find(IEnumerable<PlaceAlias> all, Guid id) =>
        all.FirstOrDefault(alias => alias.Id == id) ?? throw new TenantAdminException(TenantAdminError.NotFound, "The tenant has no place name with this id.");

    private static void RequireFree(IEnumerable<PlaceAlias> all, PlaceAlias row)
    {
        if (all.Any(other => other.Id != row.Id && PlaceAliasRules.KeyOf(other) == PlaceAliasRules.KeyOf(row)))
        {
            throw Invalid("alias", PlaceAliasRules.Duplicate);
        }
    }

    private static (string Type, string Code) TargetOf(PlaceAlias alias) => (alias.TargetType, alias.TargetCode.ToUpperInvariant());

    private TenantAdminException TooMany() =>
        Invalid("alias", string.Create(CultureInfo.InvariantCulture, $"a tenant can have at most {options.MaxPerTenant} place names"));

    private static TenantAdminException Invalid(string field, string message) =>
        new(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = [new(field, message)] };

    /// <summary>The time as datetime2(3) keeps it: whole milliseconds.</summary>
    private static DateTimeOffset Stored(DateTimeOffset now) => new(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerMillisecond), TimeSpan.Zero);
}
