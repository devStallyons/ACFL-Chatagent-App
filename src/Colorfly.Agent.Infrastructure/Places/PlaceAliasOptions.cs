using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Places;

/// <summary>Section <c>Catalogue:Aliases</c> (E06 §7.1).</summary>
internal sealed class PlaceAliasOptions
{
    public const string Section = "Catalogue:Aliases";

    public int MaxPerTenant { get; set; } = 2_000;

    /// <summary>How long a process keeps the names of a tenant.</summary>
    public int RefreshSeconds { get; set; } = 60;
}

internal sealed class PlaceAliasOptionsValidator : IValidateOptions<PlaceAliasOptions>
{
    public ValidateOptionsResult Validate(string? name, PlaceAliasOptions options) => options switch
    {
        { MaxPerTenant: < 100 or > 20_000 } => ValidateOptionsResult.Fail($"{PlaceAliasOptions.Section}:MaxPerTenant must be from 100 to 20000."),
        { RefreshSeconds: < 10 or > 300 } => ValidateOptionsResult.Fail($"{PlaceAliasOptions.Section}:RefreshSeconds must be from 10 to 300."),
        _ => ValidateOptionsResult.Success,
    };
}
