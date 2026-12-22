using System.Globalization;
using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Queries;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <inheritdoc cref="IDynamicReportHarvester"/>
/// <remarks>
/// Reads only the two registry views of schema <c>ai</c> with the read-only login of the tenant (E06 §3.8 step 2), never a
/// <c>DTBL_*</c> table. The excluded areas are those of the catalogue in use.
/// </remarks>
internal sealed class DynamicReportHarvester(TenantQueryRunner runner, DraftStore store, CatalogueSource catalogue, IAuditLog audit, TimeProvider time)
    : IDynamicReportHarvester
{
    public const string RegistryNotFound = "registry_not_found";
    public const string RegistryNotFoundDetail = "dynamic report registry not exposed in schema ai";

    private const int MaxRegistryRows = 5_000;
    private const int MaxColumns = 200_000;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public async Task<HarvestSummary> HarvestAsync(TenantContext tenant, bool dryRun, Actor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(actor);
        try
        {
            var (rows, columns) = await ReadRegistryAsync(tenant, ct);
            var areas = (await CurrentAsync(ct)).Content.ExcludedAreas;
            var latest = await store.LatestAsync(tenant.TenantId, ct);
            var now = time.GetUtcNow();
            var (created, updated, unchanged, excluded) = (0, 0, 0, 0);
            var drafts = new List<NewDraft>();
            foreach (var row in rows)
            {
                var own = columns[row.TableName].ToList();
                var hash = DraftBuilder.HashOf(own);
                latest.TryGetValue(row.TableName, out var last);
                if (last is not null && last.Lmd == row.Lmd && last.ColumnsHash == hash)
                {
                    unchanged++;
                    continue;
                }

                var entry = DraftBuilder.Build(row, own);
                var area = DraftBuilder.AreaOf(row, entry, areas);
                if (area is not null)
                {
                    excluded++;
                }
                else if (last is null)
                {
                    created++;
                }
                else
                {
                    updated++;
                }

                drafts.Add(new(
                    new CatalogueDraft(
                        Guid.NewGuid(), row.TableName, row.ReportName, row.ReportIn, row.Lmd, (last?.Revision ?? 0) + 1,
                        area is null ? DraftStatuses.Draft : DraftStatuses.Excluded, area, entry, DraftBuilder.FindingsOf(own),
                        null, null, null, null, now, now),
                    hash));
            }

            if (!dryRun && drafts.Count > 0)
            {
                await store.InsertAsync(tenant.TenantId, drafts, ct);
            }

            var summary = new HarvestSummary(created, updated, unchanged, excluded, dryRun);
            await AuditAsync(tenant, actor, AuditOutcome.Succeeded, new()
            {
                ["created"] = created,
                ["updated"] = updated,
                ["unchanged"] = unchanged,
                ["excluded"] = excluded,
                ["dryRun"] = dryRun,
            });
            return summary;
        }
        catch (AdminJobException ex)
        {
            await AuditAsync(tenant, actor, AuditOutcome.Failed, new() { ["reason"] = ex.Code, ["dryRun"] = dryRun });
            throw;
        }
        catch (AuditWriteException ex)
        {
            throw new TenantAdminException(TenantAdminError.AuditUnavailable, ex.Message);
        }
        catch (RunStoreException ex)
        {
            throw new TenantAdminException(TenantAdminError.RegistryUnavailable, ex.Message);
        }
    }

    /// <summary>The active rows of the registry, once per table, and the columns of every <c>DTBL_*</c> table.</summary>
    private async Task<(List<RegistryRow> Rows, ILookup<string, RegistryColumn> Columns)> ReadRegistryAsync(TenantContext tenant, CancellationToken ct)
    {
        try
        {
            var exposed = await runner.ReadAsync(
                tenant, "SELECT OBJECT_ID(N'ai.v_dynamic_report_registry', N'V'), OBJECT_ID(N'ai.v_dynamic_report_columns', N'V');", [], 1, Timeout, ct);
            if (exposed is not [[not null, not null]])
            {
                throw new AdminJobException(RegistryNotFound, RegistryNotFoundDetail);
            }

            var registry = await runner.ReadAsync(
                tenant, "SELECT report_table_name, report_name, report_in, af, df, lmd FROM ai.v_dynamic_report_registry;", [], MaxRegistryRows, Timeout, ct);
            var described = await runner.ReadAsync(
                tenant, "SELECT table_name, column_name, ordinal_position, sql_type FROM ai.v_dynamic_report_columns;", [], MaxColumns, Timeout, ct);
            var rows = registry
                .Where(row => row[0] is string { Length: > 0 } && Flag(row[3]) != false && Flag(row[4]) != true)
                .Select(row => new RegistryRow(
                    ((string)row[0]!).Trim(),
                    Cut(row[1] as string ?? (string)row[0]!, 200),
                    row[2] is string reportIn ? Cut(reportIn.Trim(), 50) : null,
                    row[5] is DateTime lmd ? ToMilliseconds(lmd) : null))
                .DistinctBy(row => row.TableName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var columns = described
                .Where(row => row[0] is string && row[1] is string)
                .Select(row => (Table: (string)row[0]!, Column: new RegistryColumn((string)row[1]!, Convert.ToInt32(row[2] ?? 0, CultureInfo.InvariantCulture), row[3] as string ?? "")))
                .ToLookup(item => item.Table, item => item.Column, StringComparer.OrdinalIgnoreCase);
            return (rows, columns);
        }
        catch (QueryFailedException ex) when (ex.Failure is QueryFailure.PermissionDenied or QueryFailure.Drift)
        {
            throw new AdminJobException(RegistryNotFound, RegistryNotFoundDetail);
        }
        catch (QueryFailedException ex)
        {
            throw new AdminJobException("registry_unreadable", ex.Message);
        }
    }

    private async Task<CatalogueSnapshot> CurrentAsync(CancellationToken ct)
    {
        try
        {
            return await catalogue.RefreshAsync(ct);
        }
        catch (RunStoreException)
        {
            return catalogue.Current;
        }
    }

    /// <summary>Event <c>catalogue.harvest</c> (E06 §3.8 postconditions): actor, tenant and counts.</summary>
    private Task<string> AuditAsync(TenantContext tenant, Actor actor, AuditOutcome outcome, Dictionary<string, object?> payload)
    {
        payload["actorType"] = actor.Type switch { ActorType.Cli => "cli", ActorType.AdminApi => "adminApi", _ => "system" };
        payload["osUser"] = actor.OsUser;
        payload["identifier"] = tenant.Identifier;
        return audit.WriteEventAsync(new("catalogue.harvest", actor.Name, outcome) { TenantId = tenant.TenantId, Payload = payload }, CancellationToken.None);
    }

    /// <summary><c>af</c> and <c>df</c> are bits, but a portal may keep them as numbers or text.</summary>
    private static bool? Flag(object? value) => value switch
    {
        null => null,
        bool flag => flag,
        string text => text.Trim() is "1" or "Y" or "y" or "true" or "True",
        _ => Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0,
    };

    /// <summary>The <c>datetime2(3)</c> of <c>catalogue_draft</c> keeps milliseconds; so does the comparison.</summary>
    private static DateTime ToMilliseconds(DateTime value) =>
        new(value.Ticks / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond + (value.Ticks % TimeSpan.TicksPerMillisecond >= TimeSpan.TicksPerMillisecond / 2 ? TimeSpan.TicksPerMillisecond : 0), DateTimeKind.Unspecified);

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];
}
