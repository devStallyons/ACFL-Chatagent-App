using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>
/// One headless Chromium for charts and pdf files (DR-0083, BR-EXP-E09-23), started at the first use and again after a
/// crash. Every render gets a context of its own with a page, JavaScript off and every request aborted: the content is
/// set inline and may not load anything. At most <see cref="BrowserOptions.BrowserPoolSize"/> pages are open at once
/// (BR-EXP-E09-16), and each render has a time limit.
/// </summary>
internal sealed partial class ChromiumBrowser(IOptions<BrowserOptions> options, ILogger<ChromiumBrowser> logger) : IAsyncDisposable
{
    private static readonly TimeSpan CloseTime = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim pages = new(options.Value.BrowserPoolSize, options.Value.BrowserPoolSize);
    private readonly SemaphoreSlim starting = new(1, 1);
    private IPlaywright? playwright;
    private IBrowser? browser;
    private long blocked;

    /// <summary>Requests that a page tried to make and that were aborted, since the start. Zero is the norm.</summary>
    public long BlockedRequests => Interlocked.Read(ref blocked);

    /// <summary>Gives <paramref name="work"/> a new page and closes it afterwards.</summary>
    /// <param name="viewport">Size of the page in CSS pixels.</param>
    /// <param name="scale">Device pixels per CSS pixel.</param>
    /// <param name="work">What to do with the page.</param>
    /// <param name="timeout">For the wait for a page and the work together.</param>
    /// <param name="ct">Cancels the render.</param>
    /// <exception cref="TimeoutException">The time ran out.</exception>
    /// <exception cref="PlaywrightException">Chromium could not start or failed.</exception>
    public async Task<T> RenderAsync<T>((int Width, int Height) viewport, float scale, Func<IPage, Task<T>> work, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var entered = false;
        try
        {
            await pages.WaitAsync(limit.Token);
            entered = true;
            var chromium = await BrowserAsync(limit.Token);
            var context = await chromium.NewContextAsync(new()
            {
                JavaScriptEnabled = false,
                Offline = true,
                ServiceWorkers = ServiceWorkerPolicy.Block,
                ViewportSize = new() { Width = viewport.Width, Height = viewport.Height },
                DeviceScaleFactor = scale,
            }).WaitAsync(limit.Token);
            try
            {
                await context.RouteAsync("**/*", route =>
                {
                    Interlocked.Increment(ref blocked);
                    LogBlocked();
                    return route.AbortAsync();
                });
                var page = await context.NewPageAsync().WaitAsync(limit.Token);
                return await work(page).WaitAsync(limit.Token);
            }
            finally
            {
                await CloseAsync(context);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Chromium took longer than {timeout.TotalSeconds:0.#} s.");
        }
        finally
        {
            if (entered)
            {
                pages.Release();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (browser is not null)
        {
            await browser.CloseAsync().WaitAsync(CloseTime).ConfigureAwait(false);
        }

        playwright?.Dispose();
        pages.Dispose();
        starting.Dispose();
    }

    private async Task<IBrowser> BrowserAsync(CancellationToken ct)
    {
        if (browser is { IsConnected: true } running)
        {
            return running;
        }

        await starting.WaitAsync(ct);
        try
        {
            if (browser is { IsConnected: true } started)
            {
                return started;
            }

            playwright ??= await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new()
            {
                Headless = true,
                ChromiumSandbox = false, // no user namespaces without capabilities (compose: cap_drop ALL)
                Args = ["--disable-dev-shm-usage", "--disable-gpu", "--no-first-run", "--disable-extensions"],
            }).WaitAsync(ct);
            LogStarted(browser.Version);
            return browser;
        }
        finally
        {
            starting.Release();
        }
    }

    private async Task CloseAsync(IBrowserContext context)
    {
        try
        {
            await context.CloseAsync().WaitAsync(CloseTime);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            LogNotClosed(ex.GetType().Name);
        }
    }

    [LoggerMessage(EventId = 9030, EventName = "chromium.started", Level = LogLevel.Information, Message = "Chromium {version} started for charts and pdf files")]
    private partial void LogStarted(string version);

    [LoggerMessage(EventId = 9031, EventName = "chromium.request_blocked", Level = LogLevel.Warning, Message = "A page of a chart or pdf tried to load something; it was aborted")]
    private partial void LogBlocked();

    [LoggerMessage(EventId = 9032, EventName = "chromium.not_closed", Level = LogLevel.Warning, Message = "A page of Chromium could not be closed: {error}")]
    private partial void LogNotClosed(string error);
}
