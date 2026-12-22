using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Colorfly.Agent.SqlGuard;

/// <summary>From text to syntax tree and back, with the SQL Server 2022 syntax for every tenant (BR-SQL-E07-14).</summary>
internal static class SqlTree
{
    /// <summary>The parser and the visitors call themselves for every level, so they need more than a normal stack.</summary>
    private const int StackBytes = 64 * 1024 * 1024;

    /// <summary>Far more than a sensible query has. Deeper text is rejected before it is parsed.</summary>
    private const int MaxTokenDepth = 64;

    /// <summary>Signs and NOTs in a row.</summary>
    private const int MaxPrefixes = 8;

    public static TSqlFragment? Parse(string sql, out IList<ParseError> errors) =>
        new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out errors);

    /// <summary>Parses text of our own, which must be one SELECT.</summary>
    public static SelectStatement ParseOwn(string sql) =>
        Parse(sql, out var errors) is TSqlScript { Batches: [{ Statements: [SelectStatement select] }] } && errors.Count == 0
            ? select
            : throw new InvalidOperationException("SQL written by the guard is not one SELECT.");

    /// <summary>Takes whole statements only: for a smaller part the generator leaves out clauses such as WHERE without an error.</summary>
    public static string Write(SelectStatement statement)
    {
        new Sql160ScriptGenerator().GenerateScript(statement, out var text);
        return text.Trim();
    }

    public static string Write(QueryExpression query) => Write(new SelectStatement { QueryExpression = query });

    /// <summary>True when the text is nested so deeply that parsing it could end the process.</summary>
    public static bool IsTooDeep(string sql)
    {
        var tokens = new TSql160Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(sql), out _);
        int parentheses = 0, cases = 0, prefixes = 0;
        foreach (var token in tokens)
        {
            switch (token.TokenType)
            {
                case TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment:
                    continue;
                case TSqlTokenType.LeftParenthesis:
                    parentheses++;
                    break;
                case TSqlTokenType.RightParenthesis:
                    parentheses = Math.Max(0, parentheses - 1);
                    break;
                case TSqlTokenType.Case:
                    cases++;
                    break;
                case TSqlTokenType.End:
                    cases = Math.Max(0, cases - 1);
                    break;
            }

            prefixes = token.TokenType is TSqlTokenType.Not or TSqlTokenType.Minus or TSqlTokenType.Plus or TSqlTokenType.Tilde ? prefixes + 1 : 0;
            if (parentheses + cases > MaxTokenDepth || prefixes > MaxPrefixes)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The source text of a node on one line, shortened.</summary>
    public static string TextOf(TSqlFragment node, int maxLength)
    {
        if (node.ScriptTokenStream is not { } tokens || node.FirstTokenIndex < 0)
        {
            return "";
        }

        var text = new StringBuilder();
        for (var i = node.FirstTokenIndex; i <= node.LastTokenIndex && text.Length < maxLength; i++)
        {
            text.Append(tokens[i].TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment
                ? text.Length > 0 && text[^1] != ' ' ? " " : ""
                : tokens[i].Text);
        }

        return text.Length <= maxLength ? text.ToString().TrimEnd() : text.ToString(0, char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength);
    }

    /// <summary>Runs the work on a thread with a large stack: a stack overflow cannot be caught and would stop the service.</summary>
    public static T WithDeepStack<T>(Func<T> work)
    {
        T result = default!;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? error = null;
        var thread = new Thread(
            () =>
            {
                try
                {
                    result = work();
                }
                catch (Exception ex)
                {
                    error = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                }
            },
            StackBytes);
        thread.Start();
        thread.Join();
        error?.Throw();
        return result;
    }
}
