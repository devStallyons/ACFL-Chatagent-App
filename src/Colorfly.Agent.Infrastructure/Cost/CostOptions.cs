using Colorfly.Agent.Core.Cost;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Llm;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Cost;

/// <summary>Settings <c>Cost</c> (E13 §7).</summary>
public sealed class CostOptions
{
    public const string Section = "Cost";

    /// <summary>
    /// The prices of the provider. The service copies them to <c>app.price</c> when it starts. To change a price, add an
    /// entry with the day from which it counts; an existing one stays, because earlier calls refer to it.
    /// </summary>
    public IList<PriceOptions> Prices { get; } = [];
}

/// <summary>USD for a million tokens.</summary>
public sealed class PriceOptions
{
    public string ModelId { get; set; } = "";

    /// <summary><c>claude_api</c>, as in <c>app.llm_call</c>.</summary>
    public string Route { get; set; } = "";

    /// <summary>First day in India on which the price counts.</summary>
    public DateOnly EffectiveFrom { get; set; }

    public decimal? InputPerMTok { get; set; }

    /// <summary>For the lifetime in <c>Agent:Llm:CacheTtl</c>: one hour costs more than five minutes.</summary>
    public decimal? CacheWritePerMTok { get; set; }

    public decimal? CacheReadPerMTok { get; set; }

    public decimal? OutputPerMTok { get; set; }

    /// <summary>0.10 for 10 % more.</summary>
    public decimal RegionalPremium { get; set; }

    /// <summary>Where the price was read, and when.</summary>
    public string SourceRef { get; set; } = "";

    internal ModelPrice ToPrice() => new(
        ModelId, Route, EffectiveFrom, InputPerMTok!.Value, CacheWritePerMTok!.Value, CacheReadPerMTok!.Value, OutputPerMTok!.Value, RegionalPremium, SourceRef);
}

/// <summary>The service must not start without a price for its model: every call would look free, and no budget would hold.</summary>
/// <param name="time">Clock.</param>
/// <param name="developmentModel">The setting <c>Agent:Llm:DevelopmentModel</c>.</param>
internal sealed class CostOptionsValidator(TimeProvider time, string? developmentModel) : IValidateOptions<CostOptions>
{
    internal const string Route = "claude_api";

    public ValidateOptionsResult Validate(string? name, CostOptions options)
    {
        for (var i = 0; i < options.Prices.Count; i++)
        {
            if (ProblemOf(options.Prices[i]) is { } problem)
            {
                return ValidateOptionsResult.Fail($"{CostOptions.Section}:Prices:{i}: {problem}.");
            }
        }

        var today = IndiaTime.DateOf(time.GetUtcNow());
        string[] models = string.IsNullOrWhiteSpace(developmentModel) ? [ModelId.Required] : [ModelId.Required, developmentModel];
        return Array.Find(models, model => !options.Prices.Any(price => price.ModelId == model && price.EffectiveFrom <= today)) is { } missing
            ? ValidateOptionsResult.Fail($"{CostOptions.Section}:Prices needs a price for {missing} on {Route} that counts today.")
            : ValidateOptionsResult.Success;
    }

    private static string? ProblemOf(PriceOptions price)
    {
        decimal?[] prices = [price.InputPerMTok, price.CacheWritePerMTok, price.CacheReadPerMTok, price.OutputPerMTok];
        return price.ModelId.Length is 0 or > 32 ? "ModelId must have 1 to 32 characters"
            : price.Route != Route ? $"Route must be {Route}"
            : price.EffectiveFrom.Year is < 2000 or > 2100 ? "EffectiveFrom must be a day between 2000 and 2100"
            : prices.Any(usd => usd is not (>= 0 and < 100_000)) ? "each of the four prices is required, from 0 to 100000"
            : price.RegionalPremium is < 0 or > 0.5m ? "RegionalPremium must be from 0 to 0.5"
            : price.SourceRef.Length is 0 or > 200 ? "SourceRef must have 1 to 200 characters"
            : null;
    }
}
