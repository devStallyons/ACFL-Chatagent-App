using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Places;

/// <summary>Input rules of the place names (BR-CAT-E06-21). No message contains the value.</summary>
internal static class PlaceAliasRules
{
    /// <summary>Reason when the data of the tenant does not have the code.</summary>
    public const string UnknownTarget = "unknown_target";

    /// <summary>Reason when the tenant already has the name with this target.</summary>
    public const string Duplicate = "duplicate";

    private const int MaxCode = 40;
    private const int MaxPrefix = 10;

    private static readonly string[] Languages = ["en", "hi", "hinglish"];

    /// <returns>The alias in the form it is stored in, and the mistakes. With a mistake the alias must not be used.</returns>
    public static (PlaceAlias Alias, IReadOnlyList<FieldError> Errors) Check(PlaceAliasInput input, Guid id)
    {
        ArgumentNullException.ThrowIfNull(input);
        var errors = new List<FieldError>();
        var alias = input.Alias?.Normalize().Trim() ?? "";
        var language = input.Language?.Trim().ToLowerInvariant() ?? "";
        var type = input.TargetType?.Trim() ?? "";
        var code = input.TargetCode?.Trim() ?? "";
        var label = string.IsNullOrWhiteSpace(input.Label) ? null : input.Label.Normalize().Trim();
        Check("alias", IsText(alias) && PlaceAlias.Normalise(alias).Length <= PlaceAlias.MaxLength, "must have 1 to 100 characters and no control characters");
        Check("language", Languages.Contains(language), "must be en, hi or hinglish");
        Check("targetType", PlaceTargets.All.Contains(type), "must be sh_branch, state or dealer_code_prefix");
        Check("label", label is null || IsText(label), "must have at most 100 characters and no control characters");
        if (type == PlaceTargets.DealerPrefix)
        {
            Check("targetCode", code.Length is >= 1 and <= MaxPrefix && code.All(char.IsAsciiLetterOrDigit), "must have 1 to 10 letters A-Z or digits");
        }
        else
        {
            Check("targetCode", code.Length is >= 1 and <= MaxCode && !code.Any(char.IsControl), "must have 1 to 40 characters");
        }

        return (new(id, alias, language, type, code, label), errors);

        void Check(string field, bool valid, string message)
        {
            if (!valid)
            {
                errors.Add(new(field, message));
            }
        }
    }

    /// <summary>Two names with the same key are the same row.</summary>
    public static (string, string, string) KeyOf(PlaceAlias alias) =>
        (PlaceAlias.Normalise(alias.Alias), alias.TargetType, alias.TargetCode.ToUpperInvariant());

    private static bool IsText(string text) => text.Length is >= 1 and <= PlaceAlias.MaxLength && !text.Any(char.IsControl);
}
