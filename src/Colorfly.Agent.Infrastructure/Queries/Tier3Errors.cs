using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.SqlGuard;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>Codes and texts for the model when its SQL was not accepted or did not run (E07 §5.2).</summary>
internal static class Tier3Errors
{
    public const string NotAvailable = "TIER3_NOT_AVAILABLE";
    public const string Parse = "PARSE_ERROR";
    public const string Policy = "POLICY_VIOLATION";
    public const string Repeated = "SAME_SQL_REPEATED";
    public const string DryRun = "DRY_RUN_ERROR";

    private static readonly Dictionary<string, string> Advice = new(StringComparer.Ordinal)
    {
        [SqlRules.TooLong] = "The statement is too long; write a shorter one.",
        [SqlRules.ControlCharacters] = "Remove the control characters.",
        [SqlRules.MultipleStatements] = "Write one statement only.",
        [SqlRules.NotASelect] = "Only SELECT is allowed.",
        [SqlRules.SelectInto] = "Remove INTO.",
        [SqlRules.RemoteOrRowset] = "Read only the ai views; OPENJSON, OPENROWSET and similar functions are not allowed.",
        [SqlRules.MultipartName] = "Name a view only as ai.<view>, and a column as <alias>.<column>.",
        [SqlRules.SchemaNotAllowed] = "Read only views with the schema ai. Declare a common table expression before you use it, and write its name exactly as declared.",
        [SqlRules.SystemObject] = "System objects are not available.",
        [SqlRules.TempOrTableVariable] = "Use a common table expression instead of a temporary table.",
        [SqlRules.VariableOrGlobal] = "Use literals instead of variables.",
        [SqlRules.TableHint] = "Remove the table and join hints.",
        [SqlRules.QueryHint] = "Remove OPTION.",
        [SqlRules.ForClause] = "Remove FOR.",
        ["FUNCTION_NOT_ALLOWED"] = "Use only common aggregate, ranking, date, text and number functions.",
        [SqlRules.EnvironmentFunction] = "Use the explicit dates from the run context instead of the clock, and do not format values.",
        [SqlRules.UnsupportedFunctionFamily] = "JSON, XML and full-text functions are not available; use LIKE for text.",
        [SqlRules.TopPercentOrTies] = "Use TOP with a plain number.",
        [SqlRules.CapRewriteFailed] = "Use a plain number in TOP and FETCH.",
        [SqlRules.ScopeRewriteFailed] = "Use only the ai views listed in the context; do not read ai.user_scope.",
        [SqlRules.CteNameIsView] = "Give the common table expression a name that is not the name of a view.",
        ["TOO_COMPLEX"] = "Write a simpler statement with fewer joins, levels and list values.",
        ["UNSUPPORTED_SYNTAX"] = "Write it with plain SELECT syntax.",
    };

    public static Tier3Failure Violation(IReadOnlyList<GuardViolation> violations)
    {
        var advice = violations.Select(violation => Advice.GetValueOrDefault(SqlRules.Family(violation.Rule))).OfType<string>().Distinct();
        return new(Policy, string.Join(' ', advice.Take(4).DefaultIfEmpty("Only one SELECT on the ai views is allowed.")), [.. violations.Select(v => v.Rule)])
        {
            Details = new()
            {
                ["violations"] = new JsonArray([.. violations.Select(violation => (JsonNode)new JsonObject
                {
                    ["rule"] = violation.Rule,
                    ["line"] = violation.Line,
                    ["column"] = violation.Column,
                    ["near"] = violation.Near,
                })]),
            },
        };
    }

    public static Tier3Failure Syntax(SyntaxProblem problem) => new(Parse, $"Line {problem.Line}, column {problem.Column}: {problem.Message}", [Parse])
    {
        Details = new() { ["line"] = problem.Line, ["column"] = problem.Column },
    };
}

/// <param name="Code">Error code for the model.</param>
/// <param name="Message">What to do better.</param>
/// <param name="Rules">For the audit trail.</param>
internal sealed record Tier3Failure(string Code, string Message, IReadOnlyList<string> Rules)
{
    /// <summary>The rules without names that the model wrote, for logs and traces.</summary>
    public string RuleFamilies { get; } = string.Join(',', Rules.Select(SqlRules.Family).Distinct());

    public JsonObject Details { get; init; } = [];

    public ToolError ToToolError(int attempt, int correctionsLeft)
    {
        var details = (JsonObject)Details.DeepClone();
        details["attempt"] = attempt;
        details["correctionsLeft"] = correctionsLeft;
        return new(Code, Message) { Details = details };
    }
}
