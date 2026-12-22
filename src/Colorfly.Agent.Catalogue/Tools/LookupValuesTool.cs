using System.Data;
using System.Globalization;
using System.Text.Json.Nodes;
using Colorfly.Agent.Catalogue.Compile;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Catalogue.Running;
using Colorfly.Agent.Catalogue.Specs;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Places;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Scope;
using Colorfly.Agent.Core.Tools;

namespace Colorfly.Agent.Catalogue.Tools;

/// <summary>
/// <c>lookup_values</c> (FR-AGT-019): the stored names for a word of the user, only from the rows the user may see. The names
/// are text of the database, so they go to the model as data.
/// </summary>
internal sealed class LookupValuesTool(
    ICatalogue catalogue, IPlaceAliasResolver places, IAiViews views, ITenantQueryExecutor executor, ICatalogueOverrides? overrides = null) : IToolBackend
{
    private const int DefaultLimit = 10;

    /// <summary>Finds names whatever the case and the accents.</summary>
    private const string Collation = "Latin1_General_100_CI_AI";

    /// <summary>Where a place without an alias is searched (E05 §3.9, 2a).</summary>
    private static readonly string[] PlaceDimensions = [FilterReader.Branch, FilterReader.Dealer];

    private readonly ScopeGuard scopeGuard = new(executor);

    public string Name => "lookup_values";

    public async Task<ToolResult> ExecuteAsync(ToolCall toolCall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        var input = ToolArguments.Read<LookupArguments>(toolCall.Arguments);
        var view = await catalogue.ViewAsync(overrides, toolCall.Run, ct);
        try
        {
            return input.Dimension == FilterReader.Place
                ? await FindPlaceAsync(toolCall, view, input.Search, ct)
                : await FindValuesAsync(toolCall.Run, view, input, ct);
        }
        catch (SpecException ex)
        {
            return ToolResult.Failure(ToolError.From(ex.Error));
        }
    }

    private async Task<ToolResult> FindValuesAsync(RunContext run, CatalogueView view, LookupArguments input, CancellationToken ct)
    {
        var known = view.Dimensions.Where(dimension => dimension.Lookup.Enabled).Select(dimension => dimension.Id).Append(FilterReader.Place);
        if (view.Dimension(input.Dimension) is not { Lookup.Enabled: true } dimension)
        {
            throw new SpecException(SpecCodes.UnknownDimension, "There is no such dimension to look up.", "/dimension", CatalogueView.Closest(input.Dimension, known));
        }

        if (dimension.Bands.Count > 0)
        {
            return ToolResult.Success(new JsonObject { ["dimension"] = dimension.Id, ["values"] = new JsonArray([.. dimension.Bands.Select(band => (JsonNode)band.Label)]) });
        }

        // A nickname of the catalogue is replaced before the search.
        var search = FilterReader.Normalise(new(dimension.Id, QueryOperator.Equal, [input.Search]), dimension).Values[0];
        var limit = Math.Min(input.Limit ?? DefaultLimit, dimension.Lookup.MaxValues);
        var values = await ReadAsync(run, view, dimension, search, limit, ct);
        if (values.Count > 0)
        {
            return Found(dimension, search, values);
        }

        // For a short list, the names that do exist help more than "nothing found".
        values = await ReadAsync(run, view, dimension, null, dimension.Lookup.MaxValues, ct);
        var all = values.Count > 0 && values.Count < dimension.Lookup.MaxValues;
        return ToolResult.Success(new JsonObject
        {
            ["dimension"] = dimension.Id,
            ["found"] = 0,
            ["ambiguity"] = all
                ? "No name fits. The untrusted block has all names of this dimension that the user can see. If none is meant, ask the user."
                : "No name fits among those the user can see. Try another spelling or dimension once, then ask the user.",
        }) with
        {
            Untrusted = all ? values : [],
            Summary = new() { ["dimension"] = dimension.Id, ["found"] = 0 },
        };
    }

    /// <summary>Several names without an exact one are marked as ambiguous (BR-AGT-E05-05 c).</summary>
    private static ToolResult Found(DimensionEntry dimension, string search, List<string> values)
    {
        var body = new JsonObject
        {
            ["dimension"] = dimension.Id,
            ["found"] = values.Count,
            ["values"] = "in the untrusted block, the best first; use one exactly as written in a filter",
        };
        var isOpen = values.Count > 1
            && CultureInfo.InvariantCulture.CompareInfo.Compare(values[0], search, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) != 0;
        if (isOpen)
        {
            body["ambiguity"] = "Several names fit. When the user means all of them, filter by all of them. Otherwise ask which one.";
        }

        return ToolResult.Success(body) with
        {
            Untrusted = values,
            Choices = isOpen ? [.. values.Select(value => new ClarificationChoice(Short(value), value))] : [],
            Summary = new() { ["dimension"] = dimension.Id, ["found"] = values.Count },
        };
    }

    private async Task<List<string>> ReadAsync(RunContext run, CatalogueView view, DimensionEntry dimension, string? search, int limit, CancellationToken ct)
    {
        var parameters = new SqlParameters();
        var writer = new SourceWriter(dimension.View, view.Snapshot.Graph, parameters);
        var column = writer.Dimension(dimension);
        var text = new SqlType(SqlDbType.NVarChar, 200);
        var sensitive = dimension.Pii != Pii.None;
        var order = search is null ? "x.[value] ASC" : $"CASE WHEN x.[value] COLLATE {Collation} = {parameters.Add(text, search, sensitive)} THEN 0 ELSE 1 END, x.[value] ASC";

        // Every word has to occur, in any order: "reno pro" finds "Reno 12 Pro".
        var words = (search ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase);
        var conditions = words.Select(word => $"{column} COLLATE {Collation} LIKE {parameters.Add(text, SourceWriter.Pattern(word, prefix: false), sensitive)}")
            .Prepend($"{column} IS NOT NULL").ToList();
        if (writer.Scope(ScopeOf(dimension.View), run.RequireScope()) is { } rows)
        {
            conditions.Add(rows);
        }

        var sql = MetricCompiler.Join(
        [
            $"SELECT TOP ({MetricCompiler.Number(limit)})",
            "    x.[value] AS [value]",
            "FROM (",
            $"    SELECT DISTINCT {column} AS [value]",
            .. writer.FromLines().Select(line => "    " + line),
            .. conditions.Select((condition, i) => (i == 0 ? "    WHERE " : "      AND ") + condition),
            ") AS x",
            $"ORDER BY {order}",
        ]) + ";";
        var found = await executor.LookupAsync(new(run, null, QueryPurpose.Lookup, sql, parameters.All), ct);
        return [.. found.Select(row => Convert.ToString(row[0], CultureInfo.InvariantCulture)).OfType<string>()];
    }

    /// <summary>A view with rows of dealers has a scope column; any other view is not for a user.</summary>
    private ScopeRule ScopeOf(string view)
    {
        var known = views.Find(view) ?? throw new InvalidOperationException($"{view} is not in ai-views.yaml.");
        if (known.ScopeNeutral)
        {
            return new() { KeyType = ScopeKeyType.None, Mode = ScopeMode.Unscoped };
        }

        var column = known.Scope.Count > 0 ? known.Scope[0] : throw new InvalidOperationException($"{view} has no scope column.");
        return new()
        {
            Column = column.Column,
            KeyType = SourceWriter.KeyTypeOf(column.Key),
            Mode = ScopeMode.Predicate,
        };
    }

    /// <summary>A place name becomes a branch or the beginning of a dealer code (E06 §3.9).</summary>
    private async Task<ToolResult> FindPlaceAsync(ToolCall toolCall, CatalogueView view, string search, CancellationToken ct)
    {
        var targets = (await places.ResolveAsync(toolCall.Run.Caller.TenantId, search, ct)).Where(alias => alias.TargetType != PlaceTargets.State).ToList();
        var usable = new List<PlaceAlias>();
        foreach (var alias in targets)
        {
            if (await IsInScopeAsync(toolCall.Run, view, alias, ct))
            {
                usable.Add(alias);
            }
        }

        if (usable.Count == 0)
        {
            // A name outside the area of the user gets here too, and looks like one that nobody has entered.
            foreach (var dimension in PlaceDimensions.Select(view.Dimension).OfType<DimensionEntry>().Where(dimension => dimension.Lookup.Enabled))
            {
                if (await ReadAsync(toolCall.Run, view, dimension, search, DefaultLimit, ct) is { Count: > 0 } values)
                {
                    var found = Found(dimension, search, values);
                    found.Body["resolvedVia"] = "dimension";
                    return found;
                }
            }
        }

        var body = new JsonObject
        {
            ["dimension"] = FilterReader.Place,
            ["found"] = usable.Count,
            ["values"] = new JsonArray([.. usable.Select(alias => (JsonNode)new JsonObject { ["value"] = ValueOf(alias), ["label"] = alias.Label ?? alias.Alias })]),
        };
        if (usable.Count > 0)
        {
            body["resolvedVia"] = "alias";
        }

        if (usable.Count != 1)
        {
            body["ambiguity"] = usable.Count > 1
                ? "The name stands for several places. Ask the user which one."
                : "The name is not known, or it is not in the area of the user. Ask which branch or dealer is meant, and do not guess.";
        }

        return ToolResult.Success(body) with
        {
            Choices = usable.Count > 1 ? [.. usable.Select(alias => new ClarificationChoice(LabelOf(alias), ValueOf(alias)))] : [],
            Summary = new()
            {
                ["dimension"] = FilterReader.Place,
                ["found"] = usable.Count,
                ["aliases"] = new JsonArray([.. usable.Select(alias => (JsonNode)new JsonObject { ["id"] = alias.Id, ["target"] = ValueOf(alias) })]),
            },
        };
    }

    private async Task<bool> IsInScopeAsync(RunContext run, CatalogueView view, PlaceAlias alias, CancellationToken ct)
    {
        if (run.RequireScope() is not { All: false } scope)
        {
            return true;
        }

        if (alias.TargetType == PlaceTargets.DealerPrefix)
        {
            return scope.DealerCodes.Any(code => code.StartsWith(alias.TargetCode, StringComparison.OrdinalIgnoreCase));
        }

        try
        {
            var branch = view.Snapshot.Content.Dimensions[FilterReader.Branch];
            await scopeGuard.CheckAsync(run, view.Snapshot.Graph, [new(branch, QueryOperator.Equal, [alias.TargetCode])], ct);
            return true;
        }
        catch (SpecException)
        {
            return false;
        }
    }

    private static string ValueOf(PlaceAlias alias) => $"{alias.TargetType}:{alias.TargetCode}";

    private static string LabelOf(PlaceAlias alias) => Short($"{alias.Label ?? alias.Alias} ({alias.TargetCode})");

    private static string Short(string label) => label.Length <= 80 ? label : label[..80];
}
