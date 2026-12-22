namespace Colorfly.Agent.Core.Runs;

/// <summary>Why a run that had started did not finish (E03 §5.8).</summary>
public enum RunErrorCode
{
    Internal,
    BudgetExceeded,
    ScopeUnresolved,
    TenantDbUnavailable,
    QueryTimeout,
    QueryRejected,
    LlmUnavailable,
    Cancelled,
    ServiceStopping,
}

/// <summary>
/// Ends a run with an error code of the catalogue, whose text the client gets. The message goes to the log: never put the
/// question, data or connection details into it.
/// </summary>
public sealed class RunFailedException(RunErrorCode code, string message) : Exception(message)
{
    public RunErrorCode Code { get; } = code;
}

/// <summary>Wire and database spelling of the error codes.</summary>
public static class RunErrorCodes
{
    public static string NameOf(RunErrorCode code) => code switch
    {
        RunErrorCode.Internal => "INTERNAL",
        RunErrorCode.BudgetExceeded => "BUDGET_EXCEEDED",
        RunErrorCode.ScopeUnresolved => "SCOPE_UNRESOLVED",
        RunErrorCode.TenantDbUnavailable => "TENANT_DB_UNAVAILABLE",
        RunErrorCode.QueryTimeout => "QUERY_TIMEOUT",
        RunErrorCode.QueryRejected => "QUERY_REJECTED",
        RunErrorCode.LlmUnavailable => "LLM_UNAVAILABLE",
        RunErrorCode.Cancelled => "CANCELLED",
        RunErrorCode.ServiceStopping => "SERVICE_STOPPING",
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null),
    };
}
