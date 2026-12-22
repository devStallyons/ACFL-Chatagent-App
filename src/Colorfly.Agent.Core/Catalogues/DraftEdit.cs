using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Catalogues;

/// <summary>
/// A change of the reviewable fields of a draft (E14 §3.13 step 4, E06 §3.8 step 8), as the body of
/// <c>PATCH …/catalogue/drafts/{draftId}</c> or the file of <c>catalogue drafts edit --file</c>:
/// <c>{title?, synonyms?, allowedRoles?, scopeColumn?, freshnessDataset?, unitScale?, columns?: {name: {unit?, pii?}}}</c>.
/// A field that is left out stays; every field given counts as confirmed by the reviewer.
/// </summary>
public sealed partial record DraftEdit
{
    public const int MaxWords = 30;
    public const int MaxWordLength = 60;
    public const int MaxTitleLength = 80;
    public const int MaxUnitLength = 20;

    public static IReadOnlyList<string> PiiValues { get; } = ["none", "name", "phone", "email", "address", "govt_id", "other"];

    public static IReadOnlyList<string> UnitScales { get; } = ["INR", "INR_LAKH", "INR_CR", "units", "percent", "none"];

    public static IReadOnlyList<string> KeyTypes { get; } = ["dealer", "accessory_dealer", "mdd", "none"];

    public static IReadOnlyList<string> ScopeModes { get; } = ["predicate", "unscoped"];

    private static readonly string[] Fields = ["title", "synonyms", "allowedRoles", "scopeColumn", "freshnessDataset", "unitScale", "columns"];

    public DraftTitle? Title { get; init; }

    public DraftSynonyms? Synonyms { get; init; }

    public IReadOnlyList<string>? AllowedRoles { get; init; }

    public bool SetsScopeColumn { get; init; }

    public DraftScope? ScopeColumn { get; init; }

    public IReadOnlyList<string>? FreshnessDataset { get; init; }

    public string? UnitScale { get; init; }

    /// <summary>By output column name: the confirmed unit (null when the column has none) and PII flag.</summary>
    public IReadOnlyDictionary<string, ColumnEdit> Columns { get; init; } = new Dictionary<string, ColumnEdit>();

    /// <summary>The names of the fields that the edit changes, for the audit trail.</summary>
    public IReadOnlyList<string> ChangedFields { get; init; } = [];

    /// <summary>Reads the body.</summary>
    /// <exception cref="TenantAdminException">VALIDATION_FAILED naming the field.</exception>
    public static DraftEdit Parse(JsonNode? body)
    {
        if (body is not JsonObject json)
        {
            throw Invalid("body", "must be a JSON object");
        }

        var unknown = json.Select(field => field.Key).Where(name => !Fields.Contains(name, StringComparer.Ordinal)).ToList();
        if (unknown.Count > 0)
        {
            throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was changed.")
            {
                Fields = [.. unknown.Select(name => new FieldError(name, $"cannot be edited; only {string.Join(", ", Fields)} can"))],
            };
        }

        var edit = new DraftEdit { ChangedFields = [.. json.Select(field => field.Key)] };
        if (json.TryGetPropertyValue("title", out var title))
        {
            edit = edit with { Title = ReadTitle(title) };
        }

        if (json.TryGetPropertyValue("synonyms", out var synonyms))
        {
            edit = edit with { Synonyms = ReadSynonyms(synonyms) };
        }

        if (json.TryGetPropertyValue("allowedRoles", out var roles))
        {
            var list = Texts(roles, "allowedRoles", PortalRoles.All.Count, 10);
            if (list.FirstOrDefault(role => !PortalRoles.IsKnown(role)) is { } wrong)
            {
                throw Invalid("allowedRoles", $"{wrong} is not a portal role; use {string.Join(", ", PortalRoles.All)}");
            }

            edit = edit with { AllowedRoles = list };
        }

        if (json.TryGetPropertyValue("scopeColumn", out var scope))
        {
            edit = edit with { SetsScopeColumn = true, ScopeColumn = scope is null ? null : ReadScope(scope) };
        }

        if (json.TryGetPropertyValue("freshnessDataset", out var datasets))
        {
            var list = Texts(datasets, "freshnessDataset", 4, 40);
            if (list.FirstOrDefault(dataset => !DatasetPattern().IsMatch(dataset)) is { } wrong)
            {
                throw Invalid("freshnessDataset", $"{wrong} is no dataset key (lower case letters, digits and _)");
            }

            edit = edit with { FreshnessDataset = list };
        }

        if (json.TryGetPropertyValue("unitScale", out var unitScale))
        {
            edit = edit with { UnitScale = OneOf(unitScale, "unitScale", UnitScales) };
        }

        if (json.TryGetPropertyValue("columns", out var columns))
        {
            edit = edit with { Columns = ReadColumns(columns) };
        }

        return edit;
    }

    private static DraftTitle ReadTitle(JsonNode? node)
    {
        if (node is not JsonObject map || map.Select(field => field.Key).Any(key => key is not ("en" or "hi")))
        {
            throw Invalid("title", "must be an object with en and hi");
        }

        return new(Text(map["en"], "title.en", MaxTitleLength), map["hi"] is null ? null : Text(map["hi"], "title.hi", MaxTitleLength));
    }

    private static DraftSynonyms ReadSynonyms(JsonNode? node)
    {
        if (node is not JsonObject map || map.Select(field => field.Key).Any(key => key is not ("en" or "hi" or "hinglish")))
        {
            throw Invalid("synonyms", "must be an object with the lists en, hi and hinglish");
        }

        return new(List("en"), List("hi"), List("hinglish"), Suggested: false);

        IReadOnlyList<string> List(string language) =>
            map[language] is null ? [] : [.. Texts(map[language], $"synonyms.{language}", MaxWords, MaxWordLength).Distinct(StringComparer.Ordinal)];
    }

    private static DraftScope ReadScope(JsonNode node)
    {
        if (node is not JsonObject map || map.Select(field => field.Key).Any(key => key is not ("column" or "keyType" or "mode")))
        {
            throw Invalid("scopeColumn", "must be an object with column, keyType and mode");
        }

        var column = map["column"] is null ? null : Text(map["column"], "scopeColumn.column", 128);
        var mode = OneOf(map["mode"], "scopeColumn.mode", ScopeModes);
        if (column is null && mode == "predicate")
        {
            throw Invalid("scopeColumn.column", "is required with mode predicate");
        }

        return new(column, OneOf(map["keyType"], "scopeColumn.keyType", KeyTypes), mode);
    }

    private static Dictionary<string, ColumnEdit> ReadColumns(JsonNode? node)
    {
        if (node is not JsonObject map)
        {
            throw Invalid("columns", "must be an object with one {unit, pii} per output column");
        }

        var columns = new Dictionary<string, ColumnEdit>(StringComparer.Ordinal);
        foreach (var (name, value) in map)
        {
            var field = $"columns.{name}";
            if (value is not JsonObject column || column.Count == 0 || column.Select(pair => pair.Key).Any(key => key is not ("unit" or "pii")))
            {
                throw Invalid(field, "must be an object with unit, pii or both");
            }

            columns[name] = new ColumnEdit(
                column.TryGetPropertyValue("unit", out var unit),
                unit is null ? null : Text(unit, $"{field}.unit", MaxUnitLength),
                column.TryGetPropertyValue("pii", out var pii) ? OneOf(pii, $"{field}.pii", PiiValues) : null);
        }

        return columns;
    }

    private static List<string> Texts(JsonNode? node, string field, int maxItems, int maxLength) =>
        node is JsonArray items && items.Count <= maxItems
            ? [.. items.Select(item => Text(item, field, maxLength))]
            : throw Invalid(field, $"must be a list of at most {maxItems} texts");

    private static string OneOf(JsonNode? node, string field, IReadOnlyList<string> values)
    {
        var text = node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
        return text is not null && values.Contains(text, StringComparer.Ordinal) ? text : throw Invalid(field, $"must be one of {string.Join(", ", values)}");
    }

    private static string Text(JsonNode? node, string field, int max) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>().Trim() is { Length: > 0 } text && text.Length <= max
            ? text
            : throw Invalid(field, $"must hold texts of 1-{max} characters");

    private static TenantAdminException Invalid(string field, string message) =>
        new(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = [new(field, message)] };

    [GeneratedRegex("^[a-z][a-z0-9_]{1,39}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DatasetPattern();
}

/// <param name="SetsUnit">The unit was given; null then means the column has no unit.</param>
/// <param name="Unit">The confirmed unit.</param>
/// <param name="Pii">The confirmed PII flag, or null when not given.</param>
public sealed record ColumnEdit(bool SetsUnit, string? Unit, string? Pii);
