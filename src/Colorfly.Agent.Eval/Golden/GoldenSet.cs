using System.Text.Json;
using System.Text.Json.Serialization;

namespace Colorfly.Agent.Eval.Golden;

/// <summary>One version of the golden questions (E14 §7.2). The files are the source; a version that was imported never changes.</summary>
/// <param name="Version">Name of the folder.</param>
/// <param name="SnapshotId">The frozen data the questions are made for.</param>
/// <param name="DefaultAsOf">The "now" of a question that names none.</param>
/// <param name="Sha256">Hash over the files.</param>
/// <param name="Questions">Single questions and the steps of chains, in the order of the files.</param>
public sealed record GoldenSet(string Version, string SnapshotId, DateTimeOffset DefaultAsOf, string Sha256, IReadOnlyList<GoldenQuestion> Questions)
{
    /// <summary>The questions that are asked one after the other in one thread: a single question, or a whole chain.</summary>
    public IReadOnlyList<GoldenItem> Items =>
        [.. Questions.GroupBy(question => question.ChainId ?? question.Id, StringComparer.Ordinal).Select(group => new GoldenItem(group.Key, [.. group.OrderBy(question => question.Step)]))];
}

/// <param name="Id">Id of the question or chain.</param>
/// <param name="Questions">One question, or the steps in order.</param>
public sealed record GoldenItem(string Id, IReadOnlyList<GoldenQuestion> Questions)
{
    public bool IsChain => Questions[0].ChainId is not null;
}

/// <param name="Id"><c>GQ-NNNN</c>, or <c>GC-NNN.k</c> for a step.</param>
/// <param name="Question">As a user would type it.</param>
/// <param name="Language"><c>en</c>, <c>hi</c> or <c>hinglish</c>.</param>
/// <param name="Tags">For filters and counts; see <see cref="GoldenTags"/>.</param>
/// <param name="Role">Portal role of the run.</param>
/// <param name="UserRef">Stands for a user code, see <see cref="IdentityMap"/>.</param>
/// <param name="AsOf">The "now" of the run.</param>
/// <param name="Expected">What a right answer is.</param>
public sealed record GoldenQuestion(
    string Id, string Question, string Language, IReadOnlyList<string> Tags, string Role, string UserRef, DateTimeOffset AsOf, Expectation Expected)
{
    public string? ChainId { get; init; }

    /// <summary>Position in the chain, from 1.</summary>
    public int? Step { get; init; }

    /// <summary>The entry of a question bank it was made from.</summary>
    public string? SeedId { get; init; }

    /// <summary><c>all</c>, or the tenants it is for, separated by commas.</summary>
    public string TenantScope { get; init; } = AllTenants;

    public const string AllTenants = "all";

    public bool HasTag(string tag) => Tags.Contains(tag, StringComparer.Ordinal);
}

/// <summary>Tags with a meaning for the tool.</summary>
public static class GoldenTags
{
    public const string Ambiguous = "ambiguous";
    public const string OutOfScope = "out_of_scope";

    /// <summary>The definition of the figure is still open: the question is reported, but counts in no metric (BR-ADM-E14-23).</summary>
    public const string DefinitionOpen = "definition_open";
}

[JsonConverter(typeof(JsonStringEnumConverter<ExpectedKind>))]
public enum ExpectedKind
{
    [JsonStringEnumMemberName("resultSet")]
    ResultSet,

    [JsonStringEnumMemberName("clarification")]
    Clarification,

    [JsonStringEnumMemberName("refusal")]
    Refusal,

    [JsonStringEnumMemberName("confirmation")]
    Confirmation,
}

[JsonConverter(typeof(JsonStringEnumConverter<ReferenceKind>))]
public enum ReferenceKind
{
    [JsonStringEnumMemberName("sql")]
    Sql,

    [JsonStringEnumMemberName("report")]
    Report,

    [JsonStringEnumMemberName("metric")]
    Metric,

    [JsonStringEnumMemberName("csv")]
    Csv,
}

/// <summary>The <c>expected</c> part of a question; stored as <c>golden_question.expected_json</c>.</summary>
public sealed record Expectation(ExpectedKind Kind)
{
    /// <summary>The tier that should answer. Set for <see cref="ExpectedKind.ResultSet"/>.</summary>
    public int? Tier { get; init; }

    /// <summary>Gives the right result. Set for <see cref="ExpectedKind.ResultSet"/>.</summary>
    public Reference? Reference { get; init; }

    public CompareOptions Compare { get; init; } = new();

    /// <summary><c>delivery</c>, <c>schedule</c> or <c>stopSchedule</c>.</summary>
    public string? ConfirmationKind { get; init; }

    /// <summary>Compared with the category of the run when it is set.</summary>
    public string? RefusalCategory { get; init; }
}

/// <param name="Kind">Which of the other fields is set.</param>
public sealed record Reference(ReferenceKind Kind)
{
    /// <summary>One SELECT on the <c>ai</c> views. It gets the row scope of the user like SQL of the model.</summary>
    public string? Sql { get; init; }

    /// <summary>Arguments of the tool <c>answer_with_report</c> or <c>query_metric</c>.</summary>
    public JsonElement? Arguments { get; init; }

    /// <summary>Content of a CSV file with a header.</summary>
    public string? Csv { get; init; }
}

/// <summary>How the result is compared (BR-ADM-E14-05).</summary>
public sealed record CompareOptions
{
    /// <summary>The rows must come in this order.</summary>
    public bool Ordered { get; init; }

    /// <summary>The result may have no other columns.</summary>
    public bool StrictColumns { get; init; }

    /// <summary>Relative, for example 0.01 for 1 %; null takes the setting.</summary>
    public decimal? NumericTolerance { get; init; }

    /// <summary>Columns of the expected result that name a row in the report of a difference.</summary>
    public IReadOnlyList<string> KeyColumns { get; init; } = [];
}

/// <param name="Where">The file, or the id of the question.</param>
/// <param name="Problem">What is wrong.</param>
public sealed record GoldenIssue(string Where, string Problem)
{
    public override string ToString() => $"{Where}: {Problem}";
}
