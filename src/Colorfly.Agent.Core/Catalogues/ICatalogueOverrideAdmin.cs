using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Catalogues;

/// <summary>
/// Per-tenant overrides of catalogue entries (E14 §3.3, E06 §3.5, FR-CAT-008): on or off, extra synonyms, extra value synonyms.
/// They change no SQL, role or column. Routes <c>/admin/v1/tenants/{tenantId}/catalogue-overrides</c>; CLI
/// <c>catalogue entry ...</c>. Changes reach that tenant's runs within <c>Catalogue:OverrideRefreshSeconds</c>.
/// </summary>
public interface ICatalogueOverrideAdmin
{
    /// <summary><c>GET …/catalogue-overrides</c>, <c>catalogue entry list</c>.</summary>
    Task<IReadOnlyList<CatalogueOverride>> ListAsync(TenantContext tenant, CancellationToken ct);

    /// <summary><c>PUT …/catalogue-overrides/{entryId}</c>, <c>catalogue entry enable|disable|set</c>.</summary>
    /// <exception cref="TenantAdminException">400 for an unknown entry or a field that may not be overridden.</exception>
    Task<CatalogueOverride> SetAsync(TenantContext tenant, string entryId, CatalogueOverrideChange change, Actor actor, CancellationToken ct);

    /// <summary><c>DELETE …/catalogue-overrides/{entryId}</c>, <c>catalogue entry clear</c>.</summary>
    /// <exception cref="TenantAdminException">404 when the tenant has no override for the entry.</exception>
    Task DeleteAsync(TenantContext tenant, string entryId, Actor actor, CancellationToken ct);
}

/// <param name="Hi">Devanagari.</param>
public sealed record OverrideSynonyms(IReadOnlyList<string> En, IReadOnlyList<string> Hi, IReadOnlyList<string> Hinglish)
{
    public static OverrideSynonyms Empty { get; } = new([], [], []);

    public bool IsEmpty => En.Count + Hi.Count + Hinglish.Count == 0;
}

/// <summary>The stored override of one entry for one tenant.</summary>
/// <param name="EntryKind"><c>report</c>, <c>metric</c> or <c>dimension</c>.</param>
/// <param name="Enabled">Null leaves the entry as the catalogue has it.</param>
/// <param name="ValueSynonyms">For a dimension: what users write, and the value it means.</param>
public sealed record CatalogueOverride(
    string EntryId,
    string EntryKind,
    bool? Enabled,
    OverrideSynonyms? Synonyms,
    IReadOnlyDictionary<string, string>? ValueSynonyms,
    string UpdatedBy,
    DateTimeOffset UpdatedAt);

/// <summary>
/// A change of an override, as the body of the PUT: <c>{enabled?, synonyms?: {en, hi, hinglish}, valueSynonyms?: {}}</c>. A field that is
/// left out stays as it is; <c>null</c> clears it. An override with nothing left is deleted.
/// </summary>
public sealed record CatalogueOverrideChange
{
    public const int MaxSynonyms = 20;
    public const int MaxSynonymLength = 100;
    public const int MaxValueSynonyms = 50;

    private static readonly string[] Fields = ["enabled", "synonyms", "valueSynonyms"];
    private static readonly string[] Languages = ["en", "hi", "hinglish"];

    public bool SetsEnabled { get; init; }

    public bool? Enabled { get; init; }

    public bool SetsSynonyms { get; init; }

    public OverrideSynonyms? Synonyms { get; init; }

    public bool SetsValueSynonyms { get; init; }

    public IReadOnlyDictionary<string, string>? ValueSynonyms { get; init; }

    public static CatalogueOverrideChange Enable(bool enabled) => new() { SetsEnabled = true, Enabled = enabled };

    /// <summary>Reads the body of the PUT. Only the fields of E06 §3.5 may be changed per tenant (TC-CAT-044).</summary>
    /// <exception cref="TenantAdminException">VALIDATION_FAILED naming the field.</exception>
    public static CatalogueOverrideChange Parse(JsonNode? body)
    {
        if (body is not JsonObject json)
        {
            throw Invalid("body", "must be a JSON object");
        }

        // Every field that is not ours is named, so that the operator sees what cannot be done per tenant.
        var unknown = json.Select(field => field.Key).Where(name => !Fields.Contains(name, StringComparer.Ordinal)).ToList();
        if (unknown.Count > 0)
        {
            throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was changed.")
            {
                Fields = [.. unknown.Select(name => new FieldError(name, "cannot be overridden per tenant; only enabled, synonyms and valueSynonyms can"))],
            };
        }

        var change = new CatalogueOverrideChange();
        if (json.TryGetPropertyValue("enabled", out var enabled))
        {
            change = change with
            {
                SetsEnabled = true,
                Enabled = enabled is null ? null : enabled.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? enabled.GetValue<bool>() : throw Invalid("enabled", "must be true, false or null"),
            };
        }

        if (json.TryGetPropertyValue("synonyms", out var synonyms))
        {
            change = change with { SetsSynonyms = true, Synonyms = synonyms is null ? null : ReadSynonyms(synonyms) };
        }

        if (json.TryGetPropertyValue("valueSynonyms", out var values))
        {
            change = change with { SetsValueSynonyms = true, ValueSynonyms = values is null ? null : ReadValues(values) };
        }

        return change;
    }

    private static OverrideSynonyms ReadSynonyms(JsonNode node)
    {
        if (node is not JsonObject map)
        {
            throw Invalid("synonyms", "must be an object with the lists en, hi and hinglish");
        }

        if (map.Select(field => field.Key).FirstOrDefault(name => !Languages.Contains(name, StringComparer.Ordinal)) is { } other)
        {
            throw Invalid($"synonyms.{other}", "is no language; use en, hi or hinglish");
        }

        return new(List("en"), List("hi"), List("hinglish"));

        IReadOnlyList<string> List(string language)
        {
            var field = $"synonyms.{language}";
            if (map[language] is null)
            {
                return [];
            }

            if (map[language] is not JsonArray items || items.Count > MaxSynonyms)
            {
                throw Invalid(field, $"must be a list of at most {MaxSynonyms} texts");
            }

            return [.. items.Select(item => Text(item, field, MaxSynonymLength)).Distinct(StringComparer.Ordinal)];
        }
    }

    private static SortedDictionary<string, string> ReadValues(JsonNode node)
    {
        if (node is not JsonObject map || map.Count > MaxValueSynonyms)
        {
            throw Invalid("valueSynonyms", $"must be an object of at most {MaxValueSynonyms} words, each with the value it means");
        }

        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (word, value) in map)
        {
            var key = word.Trim();
            if (key.Length is 0 or > MaxSynonymLength)
            {
                throw Invalid("valueSynonyms", $"a word must have 1-{MaxSynonymLength} characters");
            }

            values[key] = Text(value, $"valueSynonyms.{key}", MaxSynonymLength);
        }

        return values;
    }

    private static string Text(JsonNode? node, string field, int max) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>().Trim() is { Length: > 0 } text && text.Length <= max
            ? text
            : throw Invalid(field, $"must hold texts of 1-{max} characters");

    private static TenantAdminException Invalid(string field, string message) =>
        new(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = [new(field, message)] };
}
