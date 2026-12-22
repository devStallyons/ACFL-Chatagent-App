using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs.Events;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>
/// A chart as PNG (UC-EXP-06): the SVG of <see cref="ChartSvg"/> on a page of the shared Chromium, offline, within
/// <c>Charts:RenderTimeoutMs</c>.
/// </summary>
internal sealed class ChromiumChartRenderer(ChromiumBrowser browser, IOptions<BrowserOptions> options) : IChartRenderer
{
    public Task<byte[]> RenderPngAsync(ChartPart chart, int scale, ReplyLanguage language, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(scale, 1);
        var html = ChartSvg.Page(chart, language);
        return browser.RenderAsync(
            (ChartSvg.Width, ChartSvg.Height),
            scale,
            async page =>
            {
                await page.SetContentAsync(html, new() { WaitUntil = WaitUntilState.Load });
                return await page.ScreenshotAsync(new() { Type = ScreenshotType.Png, FullPage = false });
            },
            TimeSpan.FromMilliseconds(options.Value.RenderTimeoutMs),
            ct);
    }
}
