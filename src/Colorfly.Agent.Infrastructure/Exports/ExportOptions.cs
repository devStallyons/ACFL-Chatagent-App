using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Runs.Events;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>Section <c>Exports</c> (E09 §7). The row cap of a file is <c>Sql:Caps:Export</c>.</summary>
internal sealed class ExportOptions
{
    public const string Section = "Exports";

    /// <summary>For reading the rows and writing the file. The files of the PoC are all made while the user waits.</summary>
    public int InlineRenderTimeoutSeconds { get; set; } = 60;

    public int MaxPerUserPerHour { get; set; } = 30;

    /// <summary>
    /// Formats of the phase; empty for all four of the MVP. A tenant can turn some off (<c>settings_json.exportFormats</c>).
    /// Empty by default because the configuration binder adds to a list and never replaces it.
    /// </summary>
    public IList<string> EnabledFormats { get; set; } = [];

    public bool IsEnabled(FileFormat format) => EnabledFormats.Count == 0 || EnabledFormats.Contains(ExportFileName.ExtensionOf(format));

    /// <summary>Rows of a docx or pdf file at most; the rest is in Excel (DR-0124).</summary>
    public int DocMaxRows { get; set; } = 500;

    public int DocMaxColumns { get; set; } = 12;

    /// <summary>For one pdf in Chromium (BR-EXP-E09-23).</summary>
    public int PdfRenderTimeoutSeconds { get; set; } = 15;

    /// <summary>Files of more rows are made by the background job <c>RenderExport</c> (BR-EXP-E09-15, FR-EXP-007).</summary>
    public int InlineMaxRows { get; set; } = 5_000;

    /// <summary>How long a run that stays connected waits for its background file (UC-EXP-02 step 5).</summary>
    public int InlineWaitSeconds { get; set; } = 90;

    /// <summary>
    /// The one automatic retry of a failed job comes after this (UC-EXP-02 E1: 30 s). A setting, so that tests need not
    /// wait half a minute.
    /// </summary>
    public int JobRetryDelaySeconds { get; set; } = 30;

    /// <summary>A job that runs longer is stopped and counts as failed.</summary>
    public int JobTimeoutSeconds { get; set; } = 300;

    /// <summary>How often a job notes that it runs and looks for a cancel, and a waiting run looks at its file.</summary>
    public int JobPollMilliseconds { get; set; } = 500;

    public ExportQueueOptions Queue { get; set; } = new();
}

/// <summary>Section <c>Exports:Queue</c>: the Hangfire queue of the background exports (BR-EXP-E09-16).</summary>
internal sealed class ExportQueueOptions
{
    /// <summary>Workers of the queue on this instance: renders that run at once, of all tenants together.</summary>
    public int Workers { get; set; } = 4;

    /// <summary>Renders of one tenant that run at once, on all instances together.</summary>
    public int MaxPerTenant { get; set; } = 2;

    /// <summary>Off: the jobs wait in the queue for another instance.</summary>
    public bool RunServer { get; set; } = true;

    /// <summary>The Hangfire queue.</summary>
    public string Name { get; set; } = "exports";

    /// <summary>A job of a tenant that has all its renders running tries again after this.</summary>
    public int WaitSeconds { get; set; } = 2;

    /// <summary>A render whose job has not noted itself for this long has died, and holds no place of its tenant.</summary>
    public int StaleSeconds { get; set; } = 60;
}

/// <summary>Section <c>Charts</c>: the Chromium that draws charts and pdf files (E09 §7).</summary>
internal sealed class BrowserOptions
{
    public const string Section = "Charts";

    public int RenderTimeoutMs { get; set; } = 5_000;

    /// <summary>Pages open at once, shared by charts and pdf files.</summary>
    public int BrowserPoolSize { get; set; } = 4;
}

/// <summary>Section <c>Files</c>.</summary>
internal sealed class FileOptions
{
    public const string Section = "Files";

    /// <summary>The volume. Only this program may read it.</summary>
    public string Root { get; set; } = "/var/lib/colorfly/files";

    /// <summary>After that a file cannot be downloaded any more, and the purge deletes it (DR-0037).</summary>
    public int ExpiryDays { get; set; } = 7;

    public long MaxBytes { get; set; } = 52_428_800;

    /// <summary>With less free space there are no new files.</summary>
    public long MinFreeBytes { get; set; } = 5_368_709_120;

    public int PurgeMinutes { get; set; } = 60;
}

internal sealed partial class ExportOptionsValidator : IValidateOptions<ExportOptions>, IValidateOptions<FileOptions>, IValidateOptions<BrowserOptions>
{
    public ValidateOptionsResult Validate(string? name, BrowserOptions options) => Result(
        Check("Charts:RenderTimeoutMs", options.RenderTimeoutMs, 1_000, 15_000),
        Check("Charts:BrowserPoolSize", options.BrowserPoolSize, 1, 8));

    public ValidateOptionsResult Validate(string? name, ExportOptions options) => Result(
        Check("Exports:InlineRenderTimeoutSeconds", options.InlineRenderTimeoutSeconds, 1, 120),
        Check("Exports:MaxPerUserPerHour", options.MaxPerUserPerHour, 1, 200),
        Check("Exports:DocMaxRows", options.DocMaxRows, 100, 2_000),
        Check("Exports:DocMaxColumns", options.DocMaxColumns, 6, 20),
        Check("Exports:PdfRenderTimeoutSeconds", options.PdfRenderTimeoutSeconds, 5, 60),
        options.EnabledFormats.All(format => format is "xlsx" or "csv" or "docx" or "pdf") ? null : "Exports:EnabledFormats may hold xlsx, csv, docx and pdf.",
        Check("Exports:InlineMaxRows", options.InlineMaxRows, 1_000, 10_000),
        Check("Exports:InlineWaitSeconds", options.InlineWaitSeconds, 30, 300),
        Check("Exports:JobRetryDelaySeconds", options.JobRetryDelaySeconds, 1, 600),
        Check("Exports:JobTimeoutSeconds", options.JobTimeoutSeconds, 30, 3_600),
        Check("Exports:JobPollMilliseconds", options.JobPollMilliseconds, 50, 5_000),
        Check("Exports:Queue:Workers", options.Queue.Workers, 1, 16),
        Check("Exports:Queue:MaxPerTenant", options.Queue.MaxPerTenant, 1, 8),
        Check("Exports:Queue:WaitSeconds", options.Queue.WaitSeconds, 1, 60),
        Check("Exports:Queue:StaleSeconds", options.Queue.StaleSeconds, 10, 3_600),
        QueueName().IsMatch(options.Queue.Name) ? null : "Exports:Queue:Name must be 1-40 lower-case letters, digits, '-' and '_'.");

    public ValidateOptionsResult Validate(string? name, FileOptions options) => Result(
        Path.IsPathRooted(options.Root) ? null : "Files:Root must be an absolute path.",
        Check("Files:ExpiryDays", options.ExpiryDays, 1, 7), // DR-0076: not longer
        Check("Files:MaxBytes", options.MaxBytes, 1_024, 104_857_600),
        Check("Files:MinFreeBytes", options.MinFreeBytes, 0, long.MaxValue),
        Check("Files:PurgeMinutes", options.PurgeMinutes, 1, 1_440));

    private static string? Check(string setting, long value, long min, long max) =>
        value < min || value > max ? FormattableString.Invariant($"{setting} must be from {min} to {max}.") : null;

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z0-9_-]{1,40}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex QueueName();

    private static ValidateOptionsResult Result(params string?[] problems) =>
        problems.OfType<string>().ToList() is { Count: > 0 } errors ? ValidateOptionsResult.Fail(errors) : ValidateOptionsResult.Success;
}
