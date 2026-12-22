using Colorfly.Agent.Core.Queries;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>Section <c>Sql</c> (E07 §7.1). The size limits of model SQL are in <c>guard/policy.yaml</c>.</summary>
internal sealed class QueryOptions
{
    public const string Section = "Sql";

    public QueryCaps Caps { get; set; } = new();

    public int CommandTimeoutSeconds { get; set; } = 30;

    public int DescribeTimeoutSeconds { get; set; } = 10;

    public int LookupTimeoutSeconds { get; set; } = 5;

    public Tier3Options Tier3 { get; set; } = new();

    public int CapOf(QueryPurpose purpose) => purpose switch
    {
        QueryPurpose.Chat => Caps.Chat,
        QueryPurpose.Export or QueryPurpose.Schedule => Caps.Export,
        QueryPurpose.Lookup => Caps.Lookup,
        _ => throw new ArgumentOutOfRangeException(nameof(purpose), purpose, "This purpose reads no rows."),
    };

    public TimeSpan TimeoutOf(QueryPurpose purpose) =>
        TimeSpan.FromSeconds(purpose == QueryPurpose.Lookup ? LookupTimeoutSeconds : CommandTimeoutSeconds);

    /// <summary>That of the purpose, or the longer one of a lookup up to that of a chat query.</summary>
    public TimeSpan TimeoutOf(QueryRequest request)
    {
        var limit = TimeoutOf(request.Purpose);
        var longest = TimeSpan.FromSeconds(CommandTimeoutSeconds);
        return request.Timeout is { } asked && asked > limit ? (asked < longest ? asked : longest) : limit;
    }
}

/// <summary>Most rows of one query. The queries read one more to know whether rows are missing.</summary>
internal sealed class QueryCaps
{
    public int Chat { get; set; } = 5_000;

    public int Export { get; set; } = 100_000;

    public int Lookup { get; set; } = 20;
}

internal sealed class Tier3Options
{
    /// <summary>Estimated seconds above which the server refuses the query before it starts; 0 turns the limit off.</summary>
    public int CostLimit { get; set; } = 300;

    /// <summary>Failed attempts of the model after the first one that a run allows.</summary>
    public int MaxCorrections { get; set; } = 3;

    public int ContextMaxViews { get; set; } = 8;

    public int ContextMaxTokens { get; set; } = 4_000;
}

internal sealed class QueryOptionsValidator : IValidateOptions<QueryOptions>
{
    public ValidateOptionsResult Validate(string? name, QueryOptions options)
    {
        var errors = new[]
        {
            Check("Sql:Caps:Chat", options.Caps.Chat, 1, 10_000),
            Check("Sql:Caps:Export", options.Caps.Export, 1, 1_000_000),
            Check("Sql:Caps:Lookup", options.Caps.Lookup, 1, 20),
            Check("Sql:CommandTimeoutSeconds", options.CommandTimeoutSeconds, 5, 120),
            Check("Sql:DescribeTimeoutSeconds", options.DescribeTimeoutSeconds, 2, 30),
            Check("Sql:LookupTimeoutSeconds", options.LookupTimeoutSeconds, 1, 30),
            Check("Sql:Tier3:CostLimit", options.Tier3.CostLimit, 0, 100_000),
            Check("Sql:Tier3:MaxCorrections", options.Tier3.MaxCorrections, 0, 3),
            Check("Sql:Tier3:ContextMaxViews", options.Tier3.ContextMaxViews, 1, 20),
            Check("Sql:Tier3:ContextMaxTokens", options.Tier3.ContextMaxTokens, 500, 20_000),
        }.OfType<string>().ToList();
        return errors.Count > 0 ? ValidateOptionsResult.Fail(errors) : ValidateOptionsResult.Success;
    }

    private static string? Check(string setting, int value, int min, int max) =>
        value < min || value > max ? FormattableString.Invariant($"{setting} must be from {min} to {max}.") : null;
}
