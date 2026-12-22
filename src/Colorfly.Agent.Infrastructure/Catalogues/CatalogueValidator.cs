using System.Data;
using System.Globalization;
using Colorfly.Agent.Catalogue.Loading;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Catalogue.Running;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Hosting;
using Colorfly.Agent.Infrastructure.Queries;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>Checks catalogue files, and whether the database of a tenant has what they use (FR-CAT-009).</summary>
public sealed class CatalogueValidator
{
    private const string DescribeSql =
        """
        SELECT error_number, name, system_type_name
        FROM sys.dm_exec_describe_first_result_set(@tsql, NULL, 0)
        ORDER BY column_ordinal;
        """;

    private const int MaxColumns = 1_024;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly TenantQueryRunner runner;
    private readonly IAuditLog audit;

    internal CatalogueValidator(TenantQueryRunner runner, IAuditLog audit)
    {
        this.runner = runner;
        this.audit = audit;
    }

    /// <summary>Reads and checks the files alone.</summary>
    /// <param name="folder">The folder with <c>catalogue.yaml</c> and <c>schema/ai-views.yaml</c>.</param>
    /// <param name="acceptPlaceholders">See <see cref="CatalogueLoadOptions.AcceptPlaceholders"/>.</param>
    /// <param name="version">See <see cref="CatalogueLoadOptions.Version"/>: for the folder of a published bundle.</param>
    public static CatalogueLoadResult Load(string folder, bool acceptPlaceholders, string? version = null)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var views = ViewsOf(folder);
        try
        {
            _ = views.All;
        }
        catch (InvalidOperationException ex)
        {
            return new(null, [new(FindingLevel.Error, AiViewsFile.Path, "", ex.Message)], 0);
        }

        return CatalogueLoader.Load(folder, new() { AcceptPlaceholders = acceptPlaceholders, Views = views, Version = version });
    }

    /// <summary>
    /// Checks the files, and then once more with the columns that the database really has. Nothing is read but names and the
    /// dates of <c>ai.data_freshness</c>. Writes the audit event <c>catalogue.validate</c>.
    /// </summary>
    /// <exception cref="TenantDbUnavailableException">The database cannot be reached.</exception>
    /// <exception cref="AuditWriteException">The check is done, but its audit event is missing.</exception>
    public async Task<CatalogueLoadResult> LoadAsync(
        string folder, bool acceptPlaceholders, TenantContext tenant, Actor actor, CancellationToken ct, string? version = null)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(actor);
        var result = Load(folder, acceptPlaceholders, version);
        if (result.Snapshot is { } snapshot)
        {
            var findings = new List<Finding>();
            var views = await DescribeAsync(tenant, ViewsOf(folder), findings, ct);
            var checkedAgain = CatalogueLoader.Load(folder, new() { AcceptPlaceholders = acceptPlaceholders, Views = views });

            // A view that is missing is reported once, not for every entry that uses it.
            var missing = findings.Select(finding => finding.Entry).ToHashSet(StringComparer.OrdinalIgnoreCase);
            findings.AddRange(checkedAgain.Findings.Where(finding => !missing.Any(view => finding.Message.Contains(view + " is not in", StringComparison.OrdinalIgnoreCase)))
                .Select(finding => finding.Level == FindingLevel.Error ? finding with { Message = $"in the database of the tenant: {finding.Message}" } : finding));
            if (!missing.Contains(FreshnessReader.View))
            {
                findings.AddRange(await CheckDatasetsAsync(tenant, DatasetsOf(snapshot.Content), ct));
            }

            result = result with { Snapshot = findings.Exists(finding => finding.Level == FindingLevel.Error) ? null : snapshot, Findings = findings };
        }

        await audit.WriteEventAsync(
            new("catalogue.validate", actor.Name, result.Snapshot is null ? AuditOutcome.Failed : AuditOutcome.Succeeded)
            {
                TenantId = tenant.TenantId,
                Payload = new Dictionary<string, object?>
                {
                    ["actorType"] = actor.Type switch { ActorType.Cli => "cli", ActorType.AdminApi => "adminApi", _ => "system" },
                    ["osUser"] = actor.OsUser,
                    ["identifier"] = tenant.Identifier,
                    ["catalogueVersion"] = result.Snapshot?.Version,
                    ["errors"] = result.Findings.Count(finding => finding.Level == FindingLevel.Error),
                    ["warnings"] = result.Findings.Count(finding => finding.Level == FindingLevel.Warning),
                },
            },
            CancellationToken.None);
        return result;
    }

    private static AiViewsFile ViewsOf(string folder) => new(new DataFolder(folder), AiViewsFile.Path);

    /// <summary>The same views with the columns of the database instead of those of the file.</summary>
    private async Task<DatabaseViews> DescribeAsync(TenantContext tenant, AiViewsFile declared, List<Finding> findings, CancellationToken ct)
    {
        var found = new List<AiView>();
        foreach (var view in declared.All)
        {
            // Names from our own file, which accepts only a-z, 0-9 and _.
            var described = await runner.ReadAsync(
                tenant, DescribeSql, [new("@tsql", SqlDbType.NVarChar, $"SELECT * FROM {view.Name};") { Size = -1 }], MaxColumns, Timeout, ct);
            if (described.Find(row => row[0] is int)?[0] is int number)
            {
                findings.Add(new(FindingLevel.Error, view.Name, "", string.Create(CultureInfo.InvariantCulture, $"cannot be read: SQL error {number}")));
                continue;
            }

            var columns = described.ToDictionary(row => (string)row[1]!, row => row[2] as string ?? "", StringComparer.OrdinalIgnoreCase);
            foreach (var column in view.Columns.Where(column => !columns.ContainsKey(column.Name)))
            {
                findings.Add(new(FindingLevel.Error, view.Name, column.Name, "is in schema/ai-views.yaml but not in the database"));
            }

            foreach (var column in view.Columns.Where(column => columns.TryGetValue(column.Name, out var type) && FamilyOf(type) != FamilyOf(column.SqlType)))
            {
                findings.Add(new(FindingLevel.Error, view.Name, column.Name, $"is {columns[column.Name]} in the database, but {column.SqlType} in schema/ai-views.yaml"));
            }

            found.Add(view with { Columns = [.. view.Columns.Where(column => columns.ContainsKey(column.Name)).Select(column => column with { SqlType = columns[column.Name] })] });
        }

        return new(found);
    }

    /// <summary>Types that a query can use in each other's place. A time of day is not a date: a filter on days would lose the last one.</summary>
    private static string FamilyOf(string sqlType)
    {
        var name = sqlType.Split('(')[0].Trim().ToLowerInvariant();
        return name switch
        {
            "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext" or "sysname" => "text",
            "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "numeric" or "float" or "real" or "money" or "smallmoney" => "number",
            "datetime" or "datetime2" or "smalldatetime" => "time",
            _ => name,
        };
    }

    /// <summary>The datasets of the active entries, with the ids of these entries.</summary>
    private static ILookup<string, string> DatasetsOf(CatalogueContent content) =>
        content.Reports.Values.Where(report => report.Status == EntryStatus.Active).SelectMany(report => report.FreshnessDataset.Select(dataset => (dataset, report.Id)))
            .Concat(content.Metrics.Values.Where(metric => metric.Status == EntryStatus.Active).SelectMany(metric => metric.FreshnessDataset.Select(dataset => (dataset, metric.Id))))
            .ToLookup(use => use.dataset, use => use.Id, StringComparer.Ordinal);

    private async Task<IEnumerable<Finding>> CheckDatasetsAsync(TenantContext tenant, ILookup<string, string> used, CancellationToken ct)
    {
        List<object?[]> rows;
        try
        {
            rows = await runner.ReadAsync(tenant, "SELECT dataset, as_of_date FROM ai.data_freshness;", [], 1_000, Timeout, ct);
        }
        catch (QueryFailedException ex)
        {
            return [new(FindingLevel.Error, FreshnessReader.View, "", ex.Message)];
        }

        var days = rows.ToLookup(row => row[0] as string ?? "", row => row[1], StringComparer.Ordinal);
        return used.Select(dataset => dataset.Key).Order(StringComparer.Ordinal).SelectMany(dataset => days[dataset].ToList() switch
        {
            [] => [new(FindingLevel.Error, FreshnessReader.View, dataset, $"has no row for this dataset, which is used by {string.Join(", ", used[dataset].Order(StringComparer.Ordinal))}")],
            [null] => [new(FindingLevel.Warning, FreshnessReader.View, dataset, "has no date: there is no data yet")],
            [_] => Array.Empty<Finding>(),
            _ => [new(FindingLevel.Error, FreshnessReader.View, dataset, "has more than one row for this dataset")],
        });
    }

    private sealed class DatabaseViews(IReadOnlyList<AiView> views) : IAiViews
    {
        public IReadOnlyList<AiView> All => views;

        public AiView? Find(string name) => views.FirstOrDefault(view => view.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }
}
