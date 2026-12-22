using System.Globalization;
using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Queries;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>
/// Sorts SQL errors (E07 §3.1 E1-E5) and writes texts that the model may read. The text of an error during execution can
/// quote a value from a table, so it is never passed on; the text of a dry run has only names, and loses those of the
/// server, the database and the login.
/// </summary>
internal static partial class QueryErrors
{
    public const int MaxLength = 300;

    private const int Timeout = -2;

    private const int CostLimit = 8649;

    public static QueryFailure KindOf(int number) => number switch
    {
        Timeout => QueryFailure.Timeout,
        CostLimit => QueryFailure.CostLimit,
        229 or 230 or 262 or 297 => QueryFailure.PermissionDenied,
        201 or 207 or 208 or 2812 or 4104 or 4121 or 8144 or 8145 => QueryFailure.Drift,
        _ => QueryFailure.Sql,
    };

    public static QueryFailedException ToFailure(SqlException exception) => Failure(KindOf(exception.Number), exception.Number);

    public static QueryFailedException Failure(QueryFailure kind, int? number) => new(kind, TextOf(kind, number), number);

    /// <param name="message">Text of the server about a statement that it did not run.</param>
    /// <param name="connection">For the names to remove.</param>
    public static string Sanitise(string message, SqlConnection connection)
    {
        var text = ServerName().Replace(message, "server '<server>'");
        text = DatabaseName().Replace(text, "database '<db>'");
        text = LoginName().Replace(text, "$1 '<login>'");
        text = Remove(text, connection.DataSource, "<server>");
        text = Remove(text, connection.Database, "<db>");
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= MaxLength ? text : text[..(MaxLength - 3)] + "...";
    }

    /// <summary>The object of a "permission denied" error, for the audit trail.</summary>
    public static string? DeniedObject(string message) => DeniedName().Match(message) is { Success: true } match ? match.Groups[1].Value : null;

    private static string TextOf(QueryFailure kind, int? number) => kind switch
    {
        QueryFailure.Timeout => "The query took longer than the time limit. Narrow the period or the filters.",
        QueryFailure.CostLimit => "The estimated cost of the query is too high. Aggregate more or narrow the period.",
        QueryFailure.PermissionDenied => "The database refused access to an object. Use only the ai views listed in the context.",
        QueryFailure.Drift => string.Create(CultureInfo.InvariantCulture, $"SQL error {number}: the database does not have an object, column or parameter with this name."),
        _ => number switch
        {
            220 or 8115 => $"SQL error {number}: a number is too large for its type. Cast to decimal(38, 4) or bigint before you add or multiply.",
            241 or 242 or 245 or 248 or 295 or 8114 => $"SQL error {number}: a value cannot be converted to the other type. Use TRY_CAST, or compare text with text.",
            512 => "SQL error 512: a subquery returned more than one value. Aggregate it, or use IN or EXISTS.",
            530 => "SQL error 530: the recursion of a common table expression does not end.",
            8134 => "SQL error 8134: division by zero. Use NULLIF(divisor, 0).",
            1205 or 1222 => $"SQL error {number}: the database was busy with other work. Try the same question with a smaller query.",
            null => "The query result cannot be read: a value does not fit its column.",
            _ => string.Create(CultureInfo.InvariantCulture, $"SQL error {number}: the database could not run the query."),
        },
    };

    private static string Remove(string text, string? name, string placeholder) =>
        string.IsNullOrEmpty(name) ? text : text.Replace(name, placeholder, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"server\s+'[^']*'", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServerName();

    [GeneratedRegex(@"database\s+'[^']*'", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DatabaseName();

    [GeneratedRegex(@"(user|login|principal)\s+'[^']*'", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LoginName();

    [GeneratedRegex(@"object\s+'([^']{1,128})'", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeniedName();
}
