namespace Colorfly.Agent.SqlGuard;

/// <summary>Reason codes of the guard (E07 §5.1.2). The model sees them.</summary>
public static class SqlRules
{
    public const string TooLong = "SQL_TOO_LONG";
    public const string ControlCharacters = "CONTROL_CHARACTERS";
    public const string MultipleStatements = "MULTIPLE_STATEMENTS";
    public const string NotASelect = "NOT_A_SELECT";
    public const string SelectInto = "SELECT_INTO";
    public const string Exec = "EXEC_NOT_ALLOWED";
    public const string RemoteOrRowset = "REMOTE_OR_ROWSET";
    public const string MultipartName = "MULTIPART_NAME";
    public const string SchemaNotAllowed = "SCHEMA_NOT_ALLOWED";
    public const string SystemObject = "SYSTEM_OBJECT";
    public const string TempOrTableVariable = "TEMP_OR_TABLE_VARIABLE";
    public const string DeclareOrSet = "DECLARE_OR_SET";
    public const string Cursor = "CURSOR";
    public const string VariableOrGlobal = "VARIABLE_OR_GLOBAL";
    public const string WaitFor = "WAITFOR";
    public const string XpSpCall = "XP_SP_CALL";
    public const string TableHint = "TABLE_HINT";
    public const string QueryHint = "QUERY_HINT";
    public const string ForClause = "FOR_CLAUSE";
    public const string EnvironmentFunction = "NONDETERMINISTIC_OR_ENV_FUNCTION";
    public const string UnsupportedFunctionFamily = "UNSUPPORTED_FUNCTION_FAMILY";
    public const string TopPercentOrTies = "TOP_PERCENT_OR_TIES";
    public const string TableSample = "TABLESAMPLE";
    public const string CapRewriteFailed = "CAP_REWRITE_FAILED";
    public const string ScopeRewriteFailed = "SCOPE_REWRITE_FAILED";

    /// <summary>A common table expression has the name of a view: the server would read the view in some places and the expression in others.</summary>
    public const string CteNameIsView = "CTE_NAME_IS_VIEW";

    public static string FunctionNotAllowed(string name) => $"FUNCTION_NOT_ALLOWED:{name}";

    public static string Unsupported(string node) => $"UNSUPPORTED_SYNTAX:{node}";

    /// <param name="metric"><c>nodes</c>, <c>depth</c>, <c>joins</c>, <c>inList</c> or <c>ctes</c>.</param>
    public static string TooComplex(string metric) => $"TOO_COMPLEX:{metric}";

    /// <summary>The code without its detail, for metrics.</summary>
    public static string Family(string rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return rule.Split(':')[0];
    }
}
