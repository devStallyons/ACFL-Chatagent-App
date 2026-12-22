using System.Globalization;
using Colorfly.Agent.Catalogue.Compile;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Conversations;

namespace Colorfly.Agent.Catalogue.Specs;

/// <summary>Checks the filters of a query and turns their texts into typed values.</summary>
internal static class FilterReader
{
    /// <summary>
    /// A place name that the alias table has turned into a branch or the beginning of a dealer code (FR-CAT-014). It is not a
    /// dimension of the files. Its value is what <c>lookup_values</c> gave, for example <c>sh_branch:SH-T01</c>.
    /// </summary>
    public const string Place = "place";

    /// <summary>Dimension with the codes of the branches.</summary>
    public const string Branch = "sh_branch";

    public const string DealerPrefix = "dealer_code_prefix";

    public const string Dealer = "dealer";
    private const int MaxValues = 50;

    /// <summary>The filter in the one form that is stored: lists sorted, names as the database writes them (BR-CAT-E06-07).</summary>
    public static QueryFilter Normalise(QueryFilter filter, DimensionEntry? dimension)
    {
        var values = filter.Op == QueryOperator.Between
            ? filter.Values
            : [.. filter.Values.Select(value => NameOf(value.Trim(), dimension)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        var op = (filter.Op, values.Count) switch
        {
            (QueryOperator.In, 1) => QueryOperator.Equal,
            (QueryOperator.NotIn, 1) => QueryOperator.NotEqual,
            _ => filter.Op,
        };
        return filter with { Op = op, Values = values };
    }

    /// <exception cref="SpecException">The operator or a value is not possible.</exception>
    public static PlannedFilter Read(QueryFilter filter, DimensionEntry dimension, string path)
    {
        if (!dimension.FilterOps.Contains(filter.Op))
        {
            throw new SpecException(
                SpecCodes.InvalidFilterOp, $"{dimension.Id} cannot be filtered with this operator.", $"{path}/op", [.. dimension.FilterOps.Select(WireName)]);
        }

        var needed = filter.Op switch { QueryOperator.Between => (2, 2), QueryOperator.In or QueryOperator.NotIn => (1, MaxValues), _ => (1, 1) };
        if (filter.Values.Count < needed.Item1 || filter.Values.Count > needed.Item2)
        {
            throw new SpecException(
                SpecCodes.InvalidParameter, string.Create(CultureInfo.InvariantCulture, $"This operator needs {needed.Item1} to {needed.Item2} values."), $"{path}/values");
        }

        return new(dimension, filter.Op, [.. filter.Values.Select((value, i) => ValueOf(value, dimension, $"{path}/values/{i}"))]);
    }

    /// <summary>The filter on the real column that a place stands for.</summary>
    /// <exception cref="SpecException">The value is not one of <c>lookup_values</c>.</exception>
    public static PlannedFilter ReadPlace(QueryFilter filter, CatalogueSnapshot snapshot, string path)
    {
        var targets = filter.Values.Select(value => value.Split(':', 2)).ToList();
        var kind = targets[0][0];
        if (filter.Op is not (QueryOperator.Equal or QueryOperator.In))
        {
            throw new SpecException(SpecCodes.InvalidFilterOp, "A place can only be compared with eq or in.", $"{path}/op", ["eq", "in"]);
        }

        if (targets.Exists(target => target.Length < 2 || target[1].Length == 0 || target[0] != kind) || kind is not (Branch or DealerPrefix)
            || (kind == DealerPrefix && targets.Count > 1))
        {
            throw new SpecException(
                SpecCodes.InvalidParameter, "The value of place must be one that lookup_values returned for the dimension place.", $"{path}/values");
        }

        return kind == Branch
            ? new(snapshot.Content.Dimensions[Branch], filter.Op, [.. targets.Select(target => target[1])])
            : new(snapshot.Content.Dimensions[Dealer], QueryOperator.Equal, [targets[0][1]]) { Prefix = true };
    }

    /// <summary>Name of the operator in the tool schemas.</summary>
    public static string WireName(QueryOperator op) => System.Text.Json.JsonSerializer.Serialize(op).Trim('"');

    /// <summary>A nickname becomes the stored name, and the label of a band or of "no value" gets its spelling.</summary>
    private static string NameOf(string value, DimensionEntry? dimension)
    {
        if (dimension is null)
        {
            return value;
        }

        var synonym = dimension.ValueSynonyms.FirstOrDefault(pair => Same(pair.Key, value)).Value;
        return dimension.Bands.FirstOrDefault(band => Same(band.Label, synonym ?? value))?.Label
            ?? (IsNull(value, dimension) ? dimension.NullLabel!.En : synonym ?? value);
    }

    private static object? ValueOf(string value, DimensionEntry dimension, string path)
    {
        if (IsNull(value, dimension))
        {
            return null;
        }

        if (dimension.Bands.Count > 0)
        {
            var index = dimension.Bands.ToList().FindIndex(band => Same(band.Label, value));
            return index >= 0
                ? index
                : throw new SpecException(SpecCodes.InvalidParameter, $"{dimension.Id} has no such value.", path, [.. dimension.Bands.Select(band => band.Label)]);
        }

        return SqlType.Parse(dimension.SqlType).Read(value)
            ?? throw new SpecException(SpecCodes.InvalidParameter, $"This is not a value of {dimension.Id}. Look it up with lookup_values.", path);
    }

    private static bool IsNull(string value, DimensionEntry dimension) =>
        dimension.NullLabel is { } label && (Same(label.En, value) || (label.Hi is { } hi && Same(hi, value)));

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
