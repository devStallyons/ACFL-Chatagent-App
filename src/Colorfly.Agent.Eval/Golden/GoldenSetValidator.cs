using Colorfly.Agent.Infrastructure.Hosting;
using Colorfly.Agent.Infrastructure.Queries;
using Colorfly.Agent.SqlGuard;

namespace Colorfly.Agent.Eval.Golden;

/// <summary>Reads a set and checks all that can be checked without a database (E14 §3.4).</summary>
/// <param name="dataRoot">Folder with <c>guard</c> and <c>catalogue</c>.</param>
public sealed class GoldenSetValidator(string dataRoot)
{
    private readonly Lazy<TSqlGuard> guard = new(() =>
    {
        var files = new DataFolder(dataRoot);
        return new(new GuardPolicyFiles(files), new AiViewsFile(files));
    });

    /// <param name="folder">The folder of the set.</param>
    /// <returns>The set when its files can be read, and everything that is wrong with it but its composition.</returns>
    /// <exception cref="InvalidOperationException">The data files of the guard are missing or wrong.</exception>
    public (GoldenSet? Set, IReadOnlyList<GoldenIssue> Issues) Validate(string folder)
    {
        var (set, found) = GoldenSetReader.Read(folder);
        var issues = found.ToList();
        foreach (var twice in (set?.Questions ?? []).GroupBy(question => question.Id, StringComparer.Ordinal).Where(group => group.Count() > 1))
        {
            issues.Add(new(twice.Key, "the id is used more than once"));
        }

        foreach (var question in set?.Questions ?? [])
        {
            if (question.Expected.Reference is { Kind: ReferenceKind.Sql, Sql: { } sql } && FindProblem(sql) is { } problem)
            {
                issues.Add(new(question.Id, $"the SQL guard does not accept the reference: {problem}"));
            }
            else if (question.Expected.Reference is { Kind: ReferenceKind.Csv, Csv: { } csv } && CsvTable.Read(csv).Problem is { } wrong)
            {
                issues.Add(new(question.Id, $"expected.reference.file {wrong}"));
            }
        }

        return (set, issues);
    }

    private string? FindProblem(string sql)
    {
        var result = guard.Value.Check(sql, GuardProfile.Tier3);
        return result.SyntaxError is { } error ? FormattableString.Invariant($"line {error.Line}: {error.Message}")
            : result.Accepted is null ? string.Join(", ", result.Violations.Select(violation => violation.Rule).Distinct())
            : null;
    }
}
