using System.Collections.Frozen;
using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Scope;
using Colorfly.Agent.Infrastructure.Hosting;
using static Colorfly.Agent.Infrastructure.Hosting.DataFolder;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>
/// Reads <c>catalogue/schema/ai-views.yaml</c> at the first use and checks it. A mistake is an
/// <see cref="InvalidOperationException"/> that names the view.
/// </summary>
internal sealed partial class AiViewsFile : IAiViews
{
    /// <summary>Decides what a user may see, so no query but that of the scope resolver may read it (FR-SEC-013).</summary>
    public const string UserScope = "ai.user_scope";

    /// <summary>Path in the folder of the catalogue.</summary>
    public const string Path = "schema/ai-views.yaml";

    private const string FileName = "catalogue/" + Path;

    private static readonly string[] PiiKinds = ["none", "name", "phone", "email", "address", "govId", "other"];

    private readonly Lazy<Content> content;

    public AiViewsFile(DataFolder files)
        : this(files, FileName)
    {
    }

    /// <param name="files">A folder.</param>
    /// <param name="path">Path of the file in it.</param>
    public AiViewsFile(DataFolder files, string path) => content = new(() => Load(files, path));

    public IReadOnlyList<AiView> All => content.Value.Views;

    /// <summary>Questions with their SQL, for the model.</summary>
    public IReadOnlyList<SqlExample> Examples => content.Value.Examples;

    public AiView? Find(string name) => content.Value.ByName.GetValueOrDefault(name);

    private static Content Load(DataFolder files, string path)
    {
        var file = files.ReadYaml<ViewsFile>(path);
        var views = new List<AiView>();
        foreach (var entry in file.Views)
        {
            if (!ViewName().IsMatch(entry.Name))
            {
                throw Problem(FileName, $"'{entry.Name}' is not the name of a view in schema ai");
            }

            views.Add(ToView(entry));
        }

        if (views.Count == 0 || views.DistinctBy(view => view.Name, StringComparer.OrdinalIgnoreCase).Count() != views.Count)
        {
            throw Problem(FileName, "it has no views, or one twice");
        }

        var byName = views.ToFrozenDictionary(view => view.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var view in views)
        {
            CheckJoins(view, byName);
        }

        if (file.Examples.Exists(example => string.IsNullOrWhiteSpace(example.Question) || string.IsNullOrWhiteSpace(example.Sql)))
        {
            throw Problem(FileName, "an example needs a question and sql");
        }

        return new(views, byName, [.. file.Examples.Select(example => new SqlExample(example.Question.Trim(), example.Sql.Trim()))]);
    }

    private static AiView ToView(ViewEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Description) || entry.Columns.Count == 0)
        {
            throw Problem(FileName, $"{entry.Name} needs a description and columns");
        }

        foreach (var column in entry.Columns)
        {
            if (!ColumnName().IsMatch(column.Name) || !TypeName().IsMatch(column.Type) || string.IsNullOrWhiteSpace(column.Description)
                || Array.IndexOf(PiiKinds, column.Pii) < 0)
            {
                throw Problem(FileName, $"column '{column.Name}' of {entry.Name} needs a name, type, description and kind of personal data");
            }
        }

        if (entry.Columns.DistinctBy(column => column.Name, StringComparer.OrdinalIgnoreCase).Count() != entry.Columns.Count)
        {
            throw Problem(FileName, $"{entry.Name} has a column twice");
        }

        if (entry.Scope is not null && entry.ScopeNeutral)
        {
            throw Problem(FileName, $"{entry.Name} has a scope and is scope_neutral");
        }

        if (entry.Name.Equals(UserScope, StringComparison.OrdinalIgnoreCase) && (entry.Scope is not null || entry.ScopeNeutral))
        {
            throw Problem(FileName, $"{UserScope} must have neither scope nor scope_neutral");
        }

        return new(
            entry.Name,
            entry.Description.Trim(),
            [.. entry.Columns.Select(column => new AiColumn(column.Name, column.Type, column.Description.Trim(), column.Pii))],
            entry.Scope is { } scope ? [ToScope(entry, scope)] : [],
            entry.ScopeNeutral,
            [.. entry.Joins.Select(join => new AiJoin(join.View, [.. join.On]))])
        {
            NoLoopJoins = entry.NoLoopJoins,
        };
    }

    private static ScopeColumn ToScope(ViewEntry entry, ScopeEntry scope)
    {
        ScopeKey? key = scope.Key switch
        {
            "dealer" => ScopeKey.Dealer,
            "accessory_dealer" => ScopeKey.AccessoryDealer,
            "mdd" => ScopeKey.Mdd,
            _ => null,
        };
        return key is { } known && entry.Columns.Exists(column => column.Name == scope.Column)
            ? new(scope.Column, known)
            : throw Problem(FileName, $"the scope of {entry.Name} needs one of its columns and the key dealer, accessory_dealer or mdd");
    }

    private static void CheckJoins(AiView view, FrozenDictionary<string, AiView> byName)
    {
        foreach (var join in view.Joins)
        {
            if (!byName.TryGetValue(join.View, out var other) || join.On.Count == 0
                || join.On.Any(pair => !Has(view, pair.Key) || !Has(other, pair.Value)))
            {
                throw Problem(FileName, $"the join of {view.Name} with '{join.View}' does not fit the columns");
            }
        }

        static bool Has(AiView view, string column) => view.Columns.Any(c => c.Name == column);
    }

    [GeneratedRegex(@"\Aai\.[a-z][a-z0-9_]{0,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ViewName();

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ColumnName();

    [GeneratedRegex(@"\A[a-z][a-z0-9]*(\((max|\d+(,\d+)?)\))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex TypeName();

    private sealed record Content(IReadOnlyList<AiView> Views, FrozenDictionary<string, AiView> ByName, IReadOnlyList<SqlExample> Examples);

    private sealed class ViewsFile
    {
        public List<ViewEntry> Views { get; set; } = [];

        public List<ExampleEntry> Examples { get; set; } = [];
    }

    private sealed class ViewEntry
    {
        public string Name { get; set; } = "";

        public string Description { get; set; } = "";

        public ScopeEntry? Scope { get; set; }

        public bool ScopeNeutral { get; set; }

        public bool NoLoopJoins { get; set; }

        public List<ColumnEntry> Columns { get; set; } = [];

        public List<JoinEntry> Joins { get; set; } = [];
    }

    private sealed class ScopeEntry
    {
        public string Column { get; set; } = "";

        public string Key { get; set; } = "";
    }

    private sealed class ColumnEntry
    {
        public string Name { get; set; } = "";

        public string Type { get; set; } = "";

        public string Description { get; set; } = "";

        public string Pii { get; set; } = "";
    }

    private sealed class JoinEntry
    {
        public string View { get; set; } = "";

        public Dictionary<string, string> On { get; set; } = [];
    }

    private sealed class ExampleEntry
    {
        public string Question { get; set; } = "";

        public string Sql { get; set; } = "";
    }
}

/// <param name="Question">A question of a user.</param>
/// <param name="Sql">SQL that the guard accepts.</param>
internal sealed record SqlExample(string Question, string Sql);
