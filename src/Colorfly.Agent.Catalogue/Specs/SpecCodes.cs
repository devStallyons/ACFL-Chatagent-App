using Colorfly.Agent.Core.Conversations;

namespace Colorfly.Agent.Catalogue.Specs;

/// <summary>Tool errors of the catalogue (E06 §5.5).</summary>
internal static class SpecCodes
{
    public const string UnknownReport = "UNKNOWN_REPORT";
    public const string UnknownMetric = "UNKNOWN_METRIC";
    public const string UnknownDimension = "UNKNOWN_DIMENSION";
    public const string UnknownFilter = "UNKNOWN_FILTER";
    public const string UnknownParameter = "UNKNOWN_PARAMETER";
    public const string InvalidParameter = "INVALID_PARAMETER";
    public const string InvalidFilterOp = "INVALID_FILTER_OP";
    public const string InvalidTimeGrain = "INVALID_TIME_GRAIN";
    public const string DateSpanExceeded = "DATE_SPAN_EXCEEDED";
    public const string IncompatibleDimension = "INCOMPATIBLE_DIMENSION";
    public const string IncompatibleMetrics = "INCOMPATIBLE_METRICS";

    /// <summary>The guard refused a query of our own compiler, or the database has other columns than declared.</summary>
    public const string InternalCompile = "INTERNAL_COMPILE";

    /// <summary>A filter value with a PII token that the thread does not have (E15 UC-SEC-04 step 7, DR-0203).</summary>
    public const string UnknownPiiToken = "UNKNOWN_PII_TOKEN";

    /// <summary>The user named a code outside the own area (BR-SEC-E15-22).</summary>
    public const string OutsideScope = "OUTSIDE_SCOPE";
}

/// <summary>Ends a check at the first error. It never leaves this assembly.</summary>
internal sealed class SpecException(SpecError error) : Exception(error.Message)
{
    public SpecException(string code, string message, string? path, IReadOnlyList<string>? validOptions = null)
        : this(new(code, message, path, validOptions ?? []))
    {
    }

    public SpecError Error { get; } = error;
}
