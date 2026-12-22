namespace Colorfly.Agent.Core.Llm;

/// <summary>Which service the model is called through.</summary>
public enum LlmRoute
{
    /// <summary>The API of Anthropic.</summary>
    ClaudeApi,
}

/// <summary>Settings <c>Agent:Llm</c> (E05 §7.1).</summary>
public sealed class LlmOptions
{
    public const string Section = "Agent:Llm";

    public LlmRoute Route { get; set; } = LlmRoute.ClaudeApi;

    /// <summary>Model of the product. Only <see cref="ModelId.Required"/> is accepted.</summary>
    public string Model { get; set; } = ModelId.Required;

    /// <summary>
    /// A cheaper model in place of <see cref="Model"/>, to try the parts around the model. Refused outside Development
    /// and never used by an evaluation, so the rule of one model (DR-0065) holds everywhere else. Empty for none.
    /// </summary>
    public string? DevelopmentModel { get; set; }

    /// <summary>Model id as it is sent.</summary>
    public string ModelInUse => string.IsNullOrWhiteSpace(DevelopmentModel) ? Model : DevelopmentModel;

    /// <summary>True when the answers do not come from the model of the product.</summary>
    public bool UsesDevelopmentModel => ModelInUse != Model;

    public ClaudeApiOptions ClaudeApi { get; set; } = new();

    /// <summary>Highest number of output tokens of one call, with the thinking of the model.</summary>
    public int MaxTokens { get; set; } = 16_000;

    public EffortOptions Effort { get; set; } = new();

    /// <summary><c>5m</c> or <c>1h</c>.</summary>
    public string CacheTtl { get; set; } = "5m";

    public TimeoutOptions Timeouts { get; set; } = new();

    public RetryOptions Retry { get; set; } = new();

    public BreakerOptions Breaker { get; set; } = new();

    /// <summary>The first setting that cannot be used, as a message that names it, or null.</summary>
    public string? FindProblem()
    {
        if (!Enum.IsDefined(Route))
        {
            return $"{Section}:Route must be ClaudeApi.";
        }

        if (ModelId.Canonical(Model) != ModelId.Required)
        {
            return $"{Section}:Model must be {ModelId.Required}; the agent uses no other model (DR-0065).";
        }

        if (UsesDevelopmentModel && !ModelId.ForDevelopment.Contains(DevelopmentModel))
        {
            return $"{Section}:DevelopmentModel must be empty or one of: {string.Join(", ", ModelId.ForDevelopment)}.";
        }

        return Range("MaxTokens", MaxTokens, 4_000, 32_000)
            ?? Range("Timeouts:FirstEventSeconds", Timeouts.FirstEventSeconds, 5, 120)
            ?? Range("Timeouts:CallSeconds", Timeouts.CallSeconds, 30, 300)
            ?? Range("Retry:MaxRetries", Retry.MaxRetries, 0, 2)
            ?? Range("Retry:WindowSeconds", Retry.WindowSeconds, 5, 20)
            ?? Range("Breaker:Failures", Breaker.Failures, 1, 100)
            ?? Range("Breaker:OpenSeconds", Breaker.OpenSeconds, 1, 600)
            ?? (CacheTtl is "5m" or "1h" ? null : $"{Section}:CacheTtl must be 5m or 1h.")
            ?? EffortProblem("Loop", Effort.Loop)
            ?? EffortProblem("AfterSql", Effort.AfterSql)
            ?? EffortProblem("Regenerate", Effort.Regenerate)
            ?? EffortProblem("Summary", Effort.Summary);
    }

    private static string? Range(string name, int value, int min, int max) =>
        value >= min && value <= max ? null : $"{Section}:{name} must be between {min} and {max}.";

    private static string? EffortProblem(string name, string? value) =>
        value is "low" or "medium" or "high" or "xhigh" or "max" ? null : $"{Section}:Effort:{name} must be low, medium, high, xhigh or max.";
}

public sealed class ClaudeApiOptions
{
    /// <summary>
    /// The operator confirms that the Anthropic organisation of the key has zero data retention (NFR-PRIV-002). Must be
    /// true outside Development.
    /// </summary>
    public bool ZdrAttested { get; set; }
}

/// <summary>How much the model thinks, by step (FR-AGT-018). Always sent.</summary>
public sealed class EffortOptions
{
    public string Loop { get; set; } = "medium";

    /// <summary>From the first <c>run_guarded_sql</c> of a run on.</summary>
    public string AfterSql { get; set; } = "high";

    /// <summary>For the second attempt after a failed number check.</summary>
    public string Regenerate { get; set; } = "medium";

    public string Summary { get; set; } = "low";
}

public sealed class TimeoutOptions
{
    public int FirstEventSeconds { get; set; } = 30;

    public int CallSeconds { get; set; } = 90;
}

public sealed class RetryOptions
{
    public int MaxRetries { get; set; } = 2;

    /// <summary>No retry starts later than this after the first failure.</summary>
    public int WindowSeconds { get; set; } = 20;
}

public sealed class BreakerOptions
{
    /// <summary>Failed calls in a row, each after its retries, that stop all calls for a while.</summary>
    public int Failures { get; set; } = 5;

    public int OpenSeconds { get; set; } = 30;
}

/// <summary>The one model of the agent (BR-AGT-E05-01, DR-0065), and what may stand in for it in Development.</summary>
public static class ModelId
{
    public const string Required = "claude-opus-5-5";

    /// <summary>What <see cref="LlmOptions.DevelopmentModel"/> accepts. <c>app.llm_call</c> has a constraint with the same ids.</summary>
    public static readonly IReadOnlyList<string> ForDevelopment = ["claude-haiku-5-5"];

    private static readonly string[] ProviderPrefixes = ["global.anthropic.", "anthropic."];

    /// <summary>The id without the prefix some providers put in front of it.</summary>
    public static string Canonical(string? configured)
    {
        var id = configured ?? "";
        var prefix = Array.Find(ProviderPrefixes, p => id.StartsWith(p, StringComparison.Ordinal));
        return prefix is null ? id : id[prefix.Length..];
    }
}
