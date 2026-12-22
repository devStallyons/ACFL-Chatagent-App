using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Queries;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Voice;

/// <summary>A dimension whose names are vocabulary hints, and where its values are counted.</summary>
/// <param name="Dimension">Id of the catalogue.</param>
/// <param name="View">The <c>ai</c> view of its values.</param>
/// <param name="Column">The column of its values.</param>
/// <param name="Rank">A view with a row per day that has the same values; null: alphabetical.</param>
internal sealed record VocabularySource(string Dimension, string View, string Column, VocabularyRank? Rank);

/// <summary>Rows of <paramref name="View"/> per value of <paramref name="Column"/> since a day of <paramref name="DateColumn"/>.</summary>
internal sealed record VocabularyRank(string View, string Column, string DateColumn);

/// <param name="Text">A name.</param>
/// <param name="Hits">Its rows in the last 90 days; null when no view counts them.</param>
internal sealed record VocabularyTerm(string Text, long? Hits);

/// <param name="Version">The new version in <c>voice_vocabulary</c>.</param>
/// <param name="TermCount">Names in the list.</param>
/// <param name="Sha256">Hash of the stored JSON.</param>
/// <param name="Dimensions">The dimensions that were read.</param>
internal sealed record VocabularyRefresh(int Version, int TermCount, byte[] Sha256, IReadOnlyList<string> Dimensions);

/// <summary>
/// The rules of UC-VOX-03 (FR-VOX-004): names of the dimensions marked <c>voiceHint</c> only, never personal data
/// (BR-VOX-E12-10), ranked by their rows of the last 90 days where a view with days has them, else alphabetically, and
/// capped at the limit of the adapters.
/// </summary>
internal static class VoiceVocabulary
{
    /// <summary>A longer name is no phrase a vendor takes.</summary>
    public const int MaxTermLength = 100;

    /// <summary>Without a setting and without an adapter that takes hints: the Azure phrase list [ASSUMPTION, UC-VOX-03].</summary>
    public const int DefaultMaxTerms = 500;

    private const int RankDays = 90;

    private static readonly TimeSpan India = TimeSpan.FromMinutes(330);

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The active dimensions marked <c>voiceHint</c> without personal data, by id.</summary>
    public static IReadOnlyList<VocabularySource> SourcesOf(CatalogueSnapshot catalogue)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        var content = catalogue.Content;
        return
        [
            .. content.Dimensions.Values
                .Where(dimension => dimension is { VoiceHint: true, Pii: Pii.None, Status: EntryStatus.Active, Bands.Count: 0 })
                .OrderBy(dimension => dimension.Id, StringComparer.Ordinal)
                .Select(dimension => new VocabularySource(dimension.Id, dimension.View, dimension.Column, RankOf(content, dimension))),
        ];
    }

    /// <summary>Counted names first, the most rows first; then all others alphabetically. One spelling per name.</summary>
    public static IReadOnlyList<string> Rank(IEnumerable<VocabularyTerm> terms, int max)
    {
        ArgumentNullException.ThrowIfNull(terms);
        var best = new Dictionary<string, VocabularyTerm>(StringComparer.OrdinalIgnoreCase);
        foreach (var term in terms)
        {
            var text = string.Join(' ', (term.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Normalize(NormalizationForm.FormC);
            if (text.Length is 0 or > MaxTermLength)
            {
                continue;
            }

            if (!best.TryGetValue(text, out var known) || (term.Hits ?? 0) > (known.Hits ?? 0))
            {
                best[text] = term with { Text = known?.Text ?? text };
            }
        }

        return
        [
            .. best.Values
                .OrderByDescending(term => term.Hits ?? 0)
                .ThenBy(term => term.Text, StringComparer.OrdinalIgnoreCase)
                .ThenBy(term => term.Text, StringComparer.Ordinal)
                .Take(max)
                .Select(term => term.Text),
        ];
    }

    /// <summary>The JSON of <c>terms_json</c> and its SHA-256 over UTF-8.</summary>
    public static (string Json, byte[] Sha256) Serialize(IReadOnlyList<string> terms)
    {
        var json = JsonSerializer.Serialize(terms, Json);
        return (json, SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    /// <summary>The first day that counts: 90 days before today in India.</summary>
    public static DateOnly SinceOf(DateTimeOffset now) => DateOnly.FromDateTime(now.ToOffset(India).DateTime).AddDays(-RankDays);

    /// <summary>
    /// The names of one dimension, at most <paramref name="max"/>, with their rows since <c>@since</c> where a view counts
    /// them. Every name is a parameter-free identifier of the checked catalogue.
    /// </summary>
    public static string SqlOf(VocabularySource source, int max)
    {
        ArgumentNullException.ThrowIfNull(source);
        var top = max.ToString(CultureInfo.InvariantCulture);
        var value = $"CAST({Quote(source.Column)} AS nvarchar(200))";
        if (source.Rank is not { } rank)
        {
            return $"""
                SELECT DISTINCT TOP ({top}) {value} AS [value], CAST(NULL AS bigint) AS [hits]
                FROM {Quote(source.View)}
                WHERE {Quote(source.Column)} IS NOT NULL
                ORDER BY [value];
                """;
        }

        return $"""
            SELECT TOP ({top}) v.[value], c.[hits]
            FROM (SELECT DISTINCT {value} AS [value] FROM {Quote(source.View)} WHERE {Quote(source.Column)} IS NOT NULL) AS v
            LEFT JOIN (
                SELECT CAST({Quote(rank.Column)} AS nvarchar(200)) AS [value], COUNT_BIG(*) AS [hits]
                FROM {Quote(rank.View)}
                WHERE {Quote(rank.DateColumn)} >= @since AND {Quote(rank.Column)} IS NOT NULL
                GROUP BY {Quote(rank.Column)}
            ) AS c ON c.[value] COLLATE DATABASE_DEFAULT = v.[value] COLLATE DATABASE_DEFAULT
            ORDER BY ISNULL(c.[hits], 0) DESC, v.[value];
            """;
    }

    /// <summary>The view of the dimension, or the first of its other views, that has a column of days of its own.</summary>
    private static VocabularyRank? RankOf(CatalogueContent content, DimensionEntry dimension)
    {
        foreach (var (view, column) in dimension.AlsoOn.Select(other => (other.View, other.Column)).Prepend((dimension.View, dimension.Column)))
        {
            var days = content.TimeDimensions.Values
                .Where(time => time.Mode == TimeMode.Range && string.Equals(time.View, view, StringComparison.OrdinalIgnoreCase)
                    && time.SqlType.StartsWith("date", StringComparison.OrdinalIgnoreCase))
                .OrderBy(time => time.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (days is not null)
            {
                return new(view, column, days.Column);
            }
        }

        return null;
    }

    private static string Quote(string name) => string.Join('.', name.Split('.').Select(part => "[" + part.Replace("]", "]]", StringComparison.Ordinal) + "]"));
}

/// <summary>
/// UC-VOX-03 for one tenant: reads the names through the read-only login of the tenant, ranks them and stores a new version
/// of <c>voice_vocabulary</c>. When the tenant database cannot be read the previous version stays (2a).
/// </summary>
internal sealed partial class VocabularyRefresher(
    TenantQueryRunner runner, VoiceStore store, SpeechProviders providers, IOptionsMonitor<VoiceOptions> options, TimeProvider time, ILogger<VocabularyRefresher> logger)
{
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The setting, else the largest list an adapter takes (3a: built even when none takes hints).</summary>
    public int MaxTerms => options.CurrentValue.Hints.MaxTerms ?? (providers.MaxHints is > 0 and var max ? max : VoiceVocabulary.DefaultMaxTerms);

    /// <exception cref="TenantDbUnavailableException">The tenant database cannot be reached; nothing was stored.</exception>
    /// <exception cref="QueryFailedException">A view could not be read; nothing was stored.</exception>
    /// <exception cref="Core.Runs.RunStoreException">The agent database cannot be used.</exception>
    public async Task<VocabularyRefresh> RefreshAsync(TenantContext tenant, CatalogueSnapshot catalogue, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        var max = MaxTerms;
        var sources = VoiceVocabulary.SourcesOf(catalogue);
        var since = VoiceVocabulary.SinceOf(time.GetUtcNow()).ToDateTime(TimeOnly.MinValue);
        var found = new List<VocabularyTerm>();
        try
        {
            foreach (var source in sources)
            {
                IReadOnlyList<QueryParameter> parameters = source.Rank is null ? [] : [new("@since", SqlDbType.Date, since)];
                var rows = await runner.ReadAsync(tenant, VoiceVocabulary.SqlOf(source, max), parameters, max, QueryTimeout, ct);
                found.AddRange(rows.Select(row => new VocabularyTerm(
                    Convert.ToString(row[0], CultureInfo.InvariantCulture) ?? "",
                    row[1] is null or DBNull ? null : Convert.ToInt64(row[1], CultureInfo.InvariantCulture))));
            }
        }
        catch (Exception ex) when (ex is TenantDbUnavailableException or QueryFailedException)
        {
            LogKept(tenant.TenantId, ex is TenantDbUnavailableException unavailable ? unavailable.Reason : ex.GetType().Name);
            throw;
        }

        var terms = VoiceVocabulary.Rank(found, max);
        var (json, sha256) = VoiceVocabulary.Serialize(terms);
        var version = await store.AddVocabularyAsync(tenant.TenantId, json, terms.Count, sha256, time.GetUtcNow(), ct);
        LogRefreshed(tenant.TenantId, version, terms.Count);
        return new(version, terms.Count, sha256, [.. sources.Select(source => source.Dimension)]);
    }

    [LoggerMessage(EventId = 12020, EventName = "voice.vocabulary_refreshed", Level = LogLevel.Information, Message = "Vocabulary version {version} of tenant {tenantId} has {terms} names")]
    private partial void LogRefreshed(Guid tenantId, int version, int terms);

    [LoggerMessage(EventId = 12021, EventName = "voice.vocabulary_kept", Level = LogLevel.Warning, Message = "The tenant database of {tenantId} could not be read; its previous vocabulary stays: {reason}")]
    private partial void LogKept(Guid tenantId, string reason);
}
