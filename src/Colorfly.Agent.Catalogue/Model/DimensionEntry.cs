using Colorfly.Agent.Core.Conversations;

namespace Colorfly.Agent.Catalogue.Model;

/// <summary>Something figures are grouped and filtered by.</summary>
internal sealed record DimensionEntry : CatalogueEntry
{
    public required string View { get; init; }

    public required string Column { get; init; }

    /// <summary>Other views with the same codes in a column of their own. No join is needed there.</summary>
    public IReadOnlyList<ViewColumn> AlsoOn { get; init; } = [];

    public required string SqlType { get; init; }

    public required IReadOnlyList<QueryOperator> FilterOps { get; init; }

    public required LookupRule Lookup { get; init; }

    /// <summary>A value is a code of the hierarchy, so a user may only name one from the own area (BR-SEC-E15-22).</summary>
    public bool Hierarchy { get; init; }

    /// <summary>Turns a number into named ranges; in rising order, the last one without an upper end.</summary>
    public IReadOnlyList<Band> Bands { get; init; } = [];

    public IReadOnlyDictionary<string, string> ValueSynonyms { get; init; } = new Dictionary<string, string>();

    /// <summary>Shown for rows without a value.</summary>
    public LocalText? NullLabel { get; init; }

    public required Pii Pii { get; init; }

    /// <summary>
    /// Its names are vocabulary hints for speech-to-text (E12 UC-VOX-03, FR-VOX-004): product, store, city and dealer names,
    /// never personal data (BR-VOX-E12-10), so only with <see cref="Pii"/> <c>none</c>.
    /// </summary>
    public bool VoiceHint { get; init; }
}

internal sealed record ViewColumn(string View, string Column);

internal sealed record LookupRule
{
    public required bool Enabled { get; init; }

    public int MaxValues { get; init; } = 20;
}

/// <param name="Label">Name of the range.</param>
/// <param name="Below">First value that no longer belongs to it; null for the last range.</param>
internal sealed record Band(string Label, int? Below = null);

internal enum TimeMode
{
    /// <summary>A day per row; periods add up.</summary>
    Range,

    /// <summary>The state on a day. Periods never add up: the newest state in the period counts.</summary>
    Snapshot,

    /// <summary>A month as text, <c>yyyy-MM</c>.</summary>
    MonthText,
}

internal sealed record TimeDimensionEntry
{
    public required string Id { get; init; }

    public required string View { get; init; }

    public required string Column { get; init; }

    public required string SqlType { get; init; }

    public TimeMode Mode { get; init; }

    /// <summary>For a snapshot whose rows are not all renewed on the same day: each value of this column has its own newest day.</summary>
    public string? SnapshotKey { get; init; }

    public required string Timezone { get; init; }

    public required IReadOnlyList<TimeGrain> Grains { get; init; }
}

internal enum JoinType
{
    Left,
    Inner,
}

/// <summary>Many rows of <see cref="From"/> to one of <see cref="To"/>.</summary>
internal sealed record JoinEntry
{
    public required string From { get; init; }

    public required string To { get; init; }

    public required JoinType Type { get; init; }

    public required IReadOnlyList<JoinKey> On { get; init; }
}

internal sealed record JoinKey(string Left, string Right);
