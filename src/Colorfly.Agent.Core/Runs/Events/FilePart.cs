using System.Text.Json.Serialization;

namespace Colorfly.Agent.Core.Runs.Events;

/// <summary><c>colorfly.file</c>: a file the user can download (E03 §5.5.4).</summary>
/// <param name="FileId"><c>fl_</c> and the random part.</param>
/// <param name="Format">File format.</param>
/// <param name="FileName">Name to save it under.</param>
/// <param name="SizeBytes">Size of the file.</param>
/// <param name="ExpiresAt">End of the retention, UTC.</param>
public sealed record FilePart(string FileId, FileFormat Format, string FileName, long SizeBytes, DateTimeOffset ExpiresAt) : RunPart
{
    public override string EventName => "colorfly.file";

    /// <summary>Path of the download, which needs the same headers as every call. Not a public link.</summary>
    public string Url => $"/v1/files/{FileId}";

    /// <summary>End of the retention, UTC.</summary>
    [JsonConverter(typeof(UtcSecondsConverter))]
    public DateTimeOffset ExpiresAt { get; init; } = ExpiresAt;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RowCount { get; init; }

    /// <summary>True when the export reached its row limit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Truncated { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<FileFormat>))]
public enum FileFormat
{
    [JsonStringEnumMemberName("xlsx")]
    Xlsx,

    [JsonStringEnumMemberName("csv")]
    Csv,

    [JsonStringEnumMemberName("docx")]
    Docx,

    [JsonStringEnumMemberName("pdf")]
    Pdf,
}
