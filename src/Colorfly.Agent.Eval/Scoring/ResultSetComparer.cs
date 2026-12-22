using System.Globalization;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Eval.Golden;
using CompareOptions = Colorfly.Agent.Eval.Golden.CompareOptions;

namespace Colorfly.Agent.Eval.Scoring;

/// <inheritdoc cref="IResultSetComparer"/>
/// <remarks>
/// A column without the right name is found by its values. Several can have the same values, for example two counts that
/// are equal in every row but in other rows, so every choice is tried until the rows fit.
/// </remarks>
public sealed class ResultSetComparer : IResultSetComparer
{
    public const decimal DefaultTolerance = 0.0001m;

    private const int MaxChoices = 256;
    private const int MaxMatching = 500;
    private const int MaxShownRows = 3;

    public CompareResult Compare(ResultTable expected, ResultTable actual, CompareOptions options)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        ArgumentNullException.ThrowIfNull(options);
        if (actual.Truncated)
        {
            return new(FailureReasons.Truncated, Text($"the answer stops after {actual.Rows.Count} rows"));
        }

        var tolerance = options.NumericTolerance ?? DefaultTolerance;
        var candidates = FindCandidates(expected, actual, tolerance);
        if (FindMissing(expected, actual, candidates) is { Count: > 0 } missing)
        {
            return new(FailureReasons.MissingColumns, $"no column for {string.Join(", ", missing)}; the answer has {actual.Columns.Count} columns");
        }

        if (options.StrictColumns && actual.Columns.Count > expected.Columns.Count)
        {
            return new(FailureReasons.WrongResult, Text($"columns: expected {expected.Columns.Count}, got {actual.Columns.Count}"));
        }

        Pairing? first = null;
        foreach (var choice in Choices(candidates.Select(candidate => candidate.Indexes).ToList()).Take(MaxChoices))
        {
            var pairing = new Pairing(expected, actual, choice, tolerance);
            if (options.Ordered ? pairing.InOrder() : pairing.InAnyOrder())
            {
                return CompareResult.Equal;
            }

            first ??= pairing;
        }

        return new(FailureReasons.WrongResult, first is null ? DescribeColumns(expected, actual, candidates) : first.Describe(options));
    }

    /// <summary>For every expected column the columns of the answer it can be.</summary>
    private static List<Candidate> FindCandidates(ResultTable expected, ResultTable actual, decimal tolerance)
    {
        var named = expected.Columns.Select(column => IndexOf(actual.Columns, column)).ToList();
        var free = Enumerable.Range(0, actual.Columns.Count).Except(named.OfType<int>()).ToList();
        return [.. expected.Columns.Select((column, i) =>
        {
            if (named[i] is { } index)
            {
                return new Candidate(true, [index]);
            }

            var values = Sort(expected.Rows.Select(row => CellValues.Read(row[i], column.Type)));
            return new(false, [.. free.Where(other => CellValues.Fit(column.Type, actual.Columns[other].Type)
                && HaveSameValues(values, Sort(actual.Rows.Select(row => CellValues.Read(row[other], column.Type))), tolerance))]);
        })];
    }

    private static int? IndexOf(IReadOnlyList<ComparedColumn> columns, ComparedColumn wanted)
    {
        var name = NameOf(wanted);
        for (var i = 0; i < columns.Count; i++)
        {
            if (NameOf(columns[i]) == name && CellValues.Fit(wanted.Type, columns[i].Type))
            {
                return i;
            }
        }

        return null;

        static string NameOf(ComparedColumn column) =>
            column.Name.Replace("_", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();
    }

    /// <summary>The expected columns for which the answer has no column that could be it, whatever its values are.</summary>
    private static List<string> FindMissing(ResultTable expected, ResultTable actual, List<Candidate> candidates)
    {
        var free = Enumerable.Range(0, actual.Columns.Count).Except(candidates.Where(c => c.Named).Select(c => c.Indexes[0])).ToList();
        var missing = new List<string>();
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].Named)
            {
                continue;
            }

            var type = expected.Columns[i].Type;
            var place = free.FindIndex(other => CellValues.Fit(type, actual.Columns[other].Type));
            if (place < 0)
            {
                missing.Add(expected.Columns[i].Name);
            }
            else
            {
                free.RemoveAt(place);
            }
        }

        return missing;
    }

    private static string DescribeColumns(ResultTable expected, ResultTable actual, List<Candidate> candidates)
    {
        var unknown = expected.Columns.Where((_, i) => candidates[i].Indexes.Count == 0).Select(column => column.Name);
        return Text($"rows: expected {expected.Rows.Count}, got {actual.Rows.Count}; no column has the values of {string.Join(", ", unknown)}");
    }

    /// <summary>Every way to give each expected column a column of its own.</summary>
    private static IEnumerable<int[]> Choices(List<IReadOnlyList<int>> candidates)
    {
        var choice = new int[candidates.Count];
        return From(0);

        IEnumerable<int[]> From(int column)
        {
            if (column == choice.Length)
            {
                yield return [.. choice];
                yield break;
            }

            foreach (var index in candidates[column].Where(index => !choice.AsSpan(0, column).Contains(index)))
            {
                choice[column] = index;
                foreach (var complete in From(column + 1))
                {
                    yield return complete;
                }
            }
        }
    }

    private static List<object?> Sort(IEnumerable<object?> values) =>
        [.. values.OrderBy(value => value as decimal?).ThenBy(value => value is decimal ? null : value?.ToString(), StringComparer.Ordinal)];

    private static bool HaveSameValues(List<object?> expected, List<object?> actual, decimal tolerance) =>
        expected.Count == actual.Count && expected.Zip(actual).All(pair => CellValues.AreEqual(pair.First, pair.Second, tolerance));

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private sealed record Candidate(bool Named, IReadOnlyList<int> Indexes);

    /// <summary>The rows of both results under one choice of columns.</summary>
    private sealed class Pairing
    {
        private readonly ResultTable source;
        private readonly decimal tolerance;
        private readonly List<object?[]> expected;
        private readonly List<object?[]> actual;

        public Pairing(ResultTable expected, ResultTable actual, int[] choice, decimal tolerance)
        {
            source = expected;
            this.tolerance = tolerance;
            this.expected = [.. expected.Rows.Select(row => row.Select((value, i) => CellValues.Read(value, expected.Columns[i].Type)).ToArray())];
            this.actual = [.. actual.Rows.Select(row => choice.Select((from, i) => CellValues.Read(row[from], expected.Columns[i].Type)).ToArray())];
        }

        public bool InOrder() => expected.Count == actual.Count && expected.Zip(actual).All(pair => AreEqual(pair.First, pair.Second));

        public bool InAnyOrder() => expected.Count == actual.Count && Match().Expected.Count == 0;

        public string Describe(CompareOptions options)
        {
            var (missing, extra) = Match();
            var counts = Text($"rows: expected {expected.Count}, got {actual.Count}");
            if (missing.Count == 0 && extra.Count == 0)
            {
                return $"{counts}; the same rows in another order";
            }

            var shown = missing.Take(MaxShownRows).Select(row => Text($"row {expected.IndexOf(row) + 1}{KeyOf(row, options)}{ChangeOf(row, extra)}"));
            return Text($"{counts}; {missing.Count} expected rows not found, {extra.Count} rows not expected")
                + (missing.Count > 0 ? $"; not found: {string.Join("; ", shown)}" : "");
        }

        /// <summary>The rows that are left when every expected row got an equal one.</summary>
        private (List<object?[]> Expected, List<object?[]> Actual) Match()
        {
            var others = actual.GroupBy(KeyOf, StringComparer.Ordinal).ToDictionary(group => group.Key, group => Sort(group), StringComparer.Ordinal);
            var missing = new List<object?[]>();
            var extra = new List<object?[]>();
            foreach (var group in expected.GroupBy(KeyOf, StringComparer.Ordinal))
            {
                var wanted = Sort(group);
                if (!others.Remove(group.Key, out var found))
                {
                    missing.AddRange(wanted);
                }
                else if (wanted.Count != found.Count || !wanted.Zip(found).All(pair => AreEqual(pair.First, pair.Second)))
                {
                    MatchOneByOne(wanted, found, missing, extra);
                }
            }

            extra.AddRange(others.Values.SelectMany(rows => rows));
            return (missing, extra);
        }

        /// <summary>
        /// With a tolerance the order of the numbers does not always show which rows belong together, so a row may take the
        /// place of another one that finds a different partner.
        /// </summary>
        private void MatchOneByOne(List<object?[]> wanted, List<object?[]> found, List<object?[]> missing, List<object?[]> extra)
        {
            var partner = new int?[found.Count];
            foreach (var (row, i) in wanted.Select((row, i) => (row, i)))
            {
                if (!(wanted.Count <= MaxMatching ? Place(i, new bool[found.Count]) : PlaceFirst(i)))
                {
                    missing.Add(row);
                }
            }

            extra.AddRange(found.Where((_, i) => partner[i] is null));

            bool PlaceFirst(int i)
            {
                var free = Enumerable.Range(0, found.Count).Where(j => partner[j] is null && AreEqual(wanted[i], found[j])).Cast<int?>().FirstOrDefault();
                if (free is { } place)
                {
                    partner[place] = i;
                }

                return free is not null;
            }

            bool Place(int i, bool[] tried)
            {
                for (var j = 0; j < found.Count; j++)
                {
                    if (!tried[j] && AreEqual(wanted[i], found[j]))
                    {
                        tried[j] = true;
                        if (partner[j] is not { } other || Place(other, tried))
                        {
                            partner[j] = i;
                            return true;
                        }
                    }
                }

                return false;
            }
        }

        private bool AreEqual(object?[] left, object?[] right)
        {
            for (var i = 0; i < left.Length; i++)
            {
                if (!CellValues.AreEqual(left[i], right[i], tolerance))
                {
                    return false;
                }
            }

            return true;
        }

        private static List<object?[]> Sort(IEnumerable<object?[]> rows)
        {
            var sorted = rows.ToList();
            sorted.Sort((left, right) => left.Zip(right).Select(pair => CellValues.CompareNumbers(pair.First, pair.Second)).FirstOrDefault(order => order != 0));
            return sorted;
        }

        /// <summary>Everything that must be equal without a tolerance.</summary>
        private string KeyOf(object?[] row) => string.Join('\u001f', row.Where((_, i) => !CellValues.IsNumber(source.Columns[i].Type))
            .Select(value => value is null ? "\u0000" : Convert.ToString(value, CultureInfo.InvariantCulture)));

        /// <summary>Names the row for a person who can look it up; nobody learns a value from it.</summary>
        private string KeyOf(object?[] row, CompareOptions options)
        {
            var keys = source.Columns.Select((column, i) => (column, i))
                .Where(key => options.KeyColumns.Contains(key.column.Name, StringComparer.OrdinalIgnoreCase))
                .Select(key => $"{key.column.Name} {Mask(key.column, row[key.i])}")
                .ToList();
            return keys.Count == 0 ? "" : $" ({string.Join(", ", keys)})";
        }

        private static string Mask(ComparedColumn column, object? value) => value switch
        {
            null => "null",
            string { Length: > 4 } text when !column.Pii && column.Type != ColumnType.Month => $"{text[..2]}***",
            string when column.Type != ColumnType.Month => "***",
            _ when column.Pii || CellValues.IsNumber(column.Type) => "***",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        };

        /// <summary>The columns in which a row with the same words has other numbers.</summary>
        private string ChangeOf(object?[] row, List<object?[]> others)
        {
            var key = KeyOf(row);
            if (others.Find(other => KeyOf(other) == key) is not { } changed)
            {
                return "";
            }

            var columns = source.Columns.Where((_, i) => !CellValues.AreEqual(row[i], changed[i], tolerance)).Select(column => column.Name);
            return $" has another {string.Join(", ", columns)}";
        }
    }
}
