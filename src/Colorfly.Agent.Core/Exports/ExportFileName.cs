using System.Globalization;
using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Exports;

/// <summary>File names of small ASCII letters (FR-EXP-010): they come from the ids of the catalogue, never from a title.</summary>
public static partial class ExportFileName
{
    private const int MaxStem = 60;
    private static readonly TimeSpan India = TimeSpan.FromMinutes(330);

    /// <summary>For example <c>top_models_20261210-1405.xlsx</c>.</summary>
    /// <param name="spec">The query behind the file.</param>
    /// <param name="format">Its format.</param>
    /// <param name="now">Time of the export.</param>
    public static string Of(QuerySpec spec, FileFormat format, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var stem = spec.Kind switch
        {
            SpecKind.Report => spec.ReportId!,
            SpecKind.Metric when spec.Metrics.Count == 1 => spec.Metrics[0],
            SpecKind.Metric => string.Create(CultureInfo.InvariantCulture, $"{spec.Metrics[0]}-and-{spec.Metrics.Count - 1}-more"),
            _ => "query",
        };
        var time = now.ToOffset(India).ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        return $"{Clean(stem)}_{time}{(spec.Kind == SpecKind.Sql ? "_unverified" : "")}.{ExtensionOf(format)}";
    }

    /// <summary>The format of an extension of <see cref="ExtensionOf"/>.</summary>
    public static FileFormat FormatOf(string extension) => extension switch
    {
        "xlsx" => FileFormat.Xlsx,
        "csv" => FileFormat.Csv,
        "docx" => FileFormat.Docx,
        "pdf" => FileFormat.Pdf,
        _ => throw new ArgumentOutOfRangeException(nameof(extension), extension, "Not a format of a file."),
    };

    public static string ExtensionOf(FileFormat format) => format switch
    {
        FileFormat.Xlsx => "xlsx",
        FileFormat.Csv => "csv",
        FileFormat.Docx => "docx",
        FileFormat.Pdf => "pdf",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    public static string MimeOf(FileFormat format) => format switch
    {
        FileFormat.Xlsx => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        FileFormat.Csv => "text/csv; charset=utf-8",
        FileFormat.Docx => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        FileFormat.Pdf => "application/pdf",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    private static string Clean(string stem)
    {
        var clean = Others().Replace(stem.ToLowerInvariant(), "-").Trim('-', '_');
        return clean.Length == 0 ? "query" : clean[..Math.Min(clean.Length, MaxStem)];
    }

    [GeneratedRegex("[^a-z0-9_]+", RegexOptions.CultureInvariant)]
    private static partial Regex Others();
}
