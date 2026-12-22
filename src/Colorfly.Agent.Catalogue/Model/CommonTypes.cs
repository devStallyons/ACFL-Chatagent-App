using System.Text.Json.Serialization;
using Colorfly.Agent.Core.Language;

namespace Colorfly.Agent.Catalogue.Model;

/// <summary>A text in the languages of the product. Hinglish is written in Latin letters, so it takes the English one.</summary>
internal sealed record LocalText
{
    public required string En { get; init; }

    public string? Hi { get; init; }

    public string In(ReplyLanguage language) => language == ReplyLanguage.Hindi && Hi is not null ? Hi : En;
}

/// <summary>What users call an entry.</summary>
internal sealed record Synonyms
{
    public IReadOnlyList<string> En { get; init; } = [];

    public IReadOnlyList<string> Hi { get; init; } = [];

    public IReadOnlyList<string> Hinglish { get; init; } = [];

    [JsonIgnore]
    public IEnumerable<string> All => En.Concat(Hi).Concat(Hinglish);
}

internal enum EntryStatus
{
    Active,

    /// <summary>Still answers old queries, but the search does not offer it (BR-CAT-E06-12).</summary>
    Deprecated,

    /// <summary>Never loaded.</summary>
    Draft,
}

/// <summary>Type of a column as the catalogue names it.</summary>
internal enum FieldType
{
    String,
    Int,
    Decimal,
    Currency,
    Percent,
    Date,
    Datetime,
    Bool,
}

/// <summary>Unit of the stored values.</summary>
internal enum UnitScale
{
    [JsonStringEnumMemberName("INR")]
    Inr,

    [JsonStringEnumMemberName("INR_LAKH")]
    InrLakh,

    [JsonStringEnumMemberName("INR_CR")]
    InrCrore,

    Units,
    Percent,
    None,
}

/// <summary>Why a ratio has no value (BR-CAT-E06-16).</summary>
internal enum ZeroBaseReason
{
    NoTarget,
    NoBase,
    NoSales,
}

/// <summary>Kind of personal data; everything but <see cref="None"/> is hidden from the model.</summary>
internal enum Pii
{
    None,
    Name,
    Phone,
    Email,
    Address,
    GovtId,
    Other,
}

internal static class PiiKindOf
{
    /// <summary>The kind for tokens and masks (E15); null for <see cref="Pii.None"/>.</summary>
    public static Core.Privacy.PiiKind? KindOf(this Pii pii) => pii switch
    {
        Pii.None => null,
        Pii.Name => Core.Privacy.PiiKind.Name,
        Pii.Phone => Core.Privacy.PiiKind.Phone,
        Pii.Email => Core.Privacy.PiiKind.Email,
        Pii.Address => Core.Privacy.PiiKind.Address,
        Pii.GovtId => Core.Privacy.PiiKind.GovId,
        _ => Core.Privacy.PiiKind.Other,
    };
}

/// <summary>How the row scope of the user reaches a query (BR-CAT-E06-19).</summary>
internal enum ScopeMode
{
    /// <summary>A condition on <see cref="ScopeRule.Column"/>.</summary>
    Predicate,

    /// <summary>Reference data without rows of a dealer.</summary>
    Unscoped,
}

/// <summary>What the codes in the scope column stand for.</summary>
internal enum ScopeKeyType
{
    Dealer,

    /// <summary>Dealers that count for accessories (<c>accessory_dealer</c> in <c>schema/ai-views.yaml</c>).</summary>
    AccessoryDealer,
    Mdd,
    None,
}

internal sealed record ScopeRule
{
    public string? Column { get; init; }

    public required ScopeKeyType KeyType { get; init; }

    public required ScopeMode Mode { get; init; }
}

/// <summary>What every searchable entry has.</summary>
internal abstract record CatalogueEntry
{
    public required string Id { get; init; }

    public required int Version { get; init; }

    public required EntryStatus Status { get; init; }

    public string? ReplacedBy { get; init; }

    public required LocalText Title { get; init; }

    public Synonyms Synonyms { get; init; } = new();

    public IReadOnlyList<string> AllowedRoles { get; init; } = [];

    public string Owner { get; init; } = "";

    public bool AllowedFor(string role) => AllowedRoles.Contains(role, StringComparer.Ordinal);
}
