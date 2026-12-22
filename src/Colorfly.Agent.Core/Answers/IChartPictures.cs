using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Answers;

/// <summary>
/// The picture of a chart for widgets that cannot draw it (E08 FR-ANS-004, §5.3 <c>pngUrl</c>): drawn by E09 and kept as a
/// file of the user for 7 days (DR-0037).
/// </summary>
public interface IChartPictures
{
    /// <param name="run">The run; the file belongs to its user.</param>
    /// <param name="chart">The chart as it is sent.</param>
    /// <param name="tier">Tier of the answer.</param>
    /// <param name="language">For the words of units.</param>
    /// <param name="ct">Cancels the drawing; the composer cancels it after <c>Answer:Charts:PngRenderTimeoutMs</c>.</param>
    /// <returns>The path of the picture, <c>/v1/files/{fileId}</c>.</returns>
    Task<string> SaveAsync(RunContext run, ChartPart chart, int tier, ReplyLanguage language, CancellationToken ct);
}
