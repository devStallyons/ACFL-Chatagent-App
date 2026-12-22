using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Runs;

/// <summary>The error code of a run whose preconditions or agent core threw an exception.</summary>
/// <param name="Code">Code of the catalogue.</param>
/// <param name="Reason">For the log.</param>
public sealed record RunFailure(RunErrorCode Code, string Reason)
{
    /// <summary>Null for an exception that nobody expected: it ends the run as <see cref="RunErrorCode.Internal"/>.</summary>
    public static RunFailure? Of(Exception exception) => exception switch
    {
        RunFailedException failed => new(failed.Code, failed.Message),
        TenantDbUnavailableException unavailable => new(RunErrorCode.TenantDbUnavailable, unavailable.Reason),

        // Of a report or metric. SQL of the model has its own rules and ends as a RunFailedException.
        QueryFailedException query => new(
            query.Failure switch
            {
                QueryFailure.Timeout => RunErrorCode.QueryTimeout,
                QueryFailure.PermissionDenied or QueryFailure.Drift or QueryFailure.CostLimit => RunErrorCode.QueryRejected,
                _ => RunErrorCode.Internal,
            },
            query.Message),
        _ => null,
    };
}
