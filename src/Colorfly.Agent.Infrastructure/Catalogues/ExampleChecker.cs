using System.Data;
using System.Globalization;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Hosting;
using Colorfly.Agent.Infrastructure.Queries;
using Colorfly.Agent.SqlGuard;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>
/// The checks of an example SQL (E06 §3.7 step 1, BR-CAT-E06-14): the E07 guard with the profile <c>tier3</c> against the
/// views of a catalogue folder, and the describe check on the database of a tenant, which runs nothing.
/// </summary>
/// <param name="runner">Reads from tenant databases.</param>
/// <param name="dataRoot">The folder with <c>guard/</c>, for the policy of the guard.</param>
internal sealed class ExampleChecker(TenantQueryRunner runner, string dataRoot)
{
    /// <summary>Prefix of the reason when the database cannot describe the SQL, for example a column that is gone.</summary>
    public const string DescribeFailed = "DESCRIBE_FAILED";

    private const string DescribeSql =
        """
        SELECT TOP (1) error_number, error_message
        FROM sys.dm_exec_describe_first_result_set(@tsql, NULL, 0)
        WHERE error_number IS NOT NULL;
        """;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>A guard for the views of the catalogue in this folder.</summary>
    public TSqlGuard GuardFor(string catalogueFolder) =>
        new(new GuardPolicyFiles(new DataFolder(dataRoot)), new AiViewsFile(new DataFolder(catalogueFolder), AiViewsFile.Path));

    /// <returns>The accepted statement, or the reason: the rules of the guard, or <c>PARSE_ERROR:line:column</c>.</returns>
    public static (GuardedSql? Accepted, string? Reason) Guard(TSqlGuard guard, string sql)
    {
        ArgumentNullException.ThrowIfNull(guard);
        var result = guard.Check(sql ?? "", GuardProfile.Tier3);
        return result switch
        {
            { Accepted: { } accepted } => (accepted, null),
            { SyntaxError: { } problem } => (null, string.Create(CultureInfo.InvariantCulture, $"PARSE_ERROR:{problem.Line}:{problem.Column}")),
            _ => (null, string.Join(", ", result.Violations.Select(violation => violation.Rule).Distinct(StringComparer.Ordinal))),
        };
    }

    /// <summary>Asks the database of the tenant for the columns of the statement; nothing runs.</summary>
    /// <returns>Null when it can be described, else <c>DESCRIBE_FAILED: SQL error N: message</c>.</returns>
    /// <exception cref="TenantDbUnavailableException">The database cannot be reached.</exception>
    public async Task<string?> DescribeAsync(TenantContext tenant, GuardedSql sql, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sql);
        List<object?[]> rows;
        try
        {
            rows = await runner.ReadAsync(tenant, DescribeSql, [new("@tsql", SqlDbType.NVarChar, sql.Text) { Size = -1 }], 1, Timeout, ct);
        }
        catch (QueryFailedException ex)
        {
            return $"{DescribeFailed}: {ex.Message}";
        }

        return rows is [[int number, var message], ..]
            ? string.Create(CultureInfo.InvariantCulture, $"{DescribeFailed}: SQL error {number}: {Short(message as string ?? "")}")
            : null;
    }

    private static string Short(string text) => text.Length <= 300 ? text : text[..300];
}
