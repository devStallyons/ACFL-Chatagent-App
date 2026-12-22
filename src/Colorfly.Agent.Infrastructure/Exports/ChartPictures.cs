using System.Globalization;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>
/// The PNG of a chart in the chat (E08 §3.1 step 9): drawn by <see cref="IChartRenderer"/> at scale 1 and kept like a file
/// of the user, 7 days, behind <c>/v1/files/{fileId}</c> (E09, DR-0037). The composer limits the time.
/// </summary>
internal sealed class ChartPictures(IChartRenderer renderer, IFileStore store, SqlFileIndex index, IOptions<FileOptions> files, TimeProvider time) : IChartPictures
{
    public async Task<string> SaveAsync(RunContext run, ChartPart chart, int tier, ReplyLanguage language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(chart);
        if (!store.HasRoom())
        {
            throw new IOException("There is no room for new files.");
        }

        var png = await renderer.RenderPngAsync(chart, scale: 1, language, ct);
        var now = time.GetUtcNow();
        var id = FileIds.New();
        var reference = string.Create(
            CultureInfo.InvariantCulture, $"{run.Caller.TenantId:D}/{now.UtcDateTime:yyyy}/{now.UtcDateTime:MM}/{now.UtcDateTime:dd}/{id}.png");
        var file = new NewFile(
            id, chart.ResultHandle, "png", string.Create(CultureInfo.InvariantCulture, $"chart-{now.UtcDateTime:yyyyMMdd-HHmm}.png"), "image/png",
            reference, tier, ReplyLanguages.TagOf(language), now, now.AddDays(files.Value.ExpiryDays))
        {
            ContainsPii = PiiMasker.SeesPii(run.Caller), // its labels are those of the table the user saw
        };
        await index.AddPictureAsync(run, file, ct);
        try
        {
            var bytes = await store.PutAsync(reference, (stream, token) => stream.WriteAsync(png, token).AsTask(), ct);
            await index.SetReadyAsync(run.Caller.TenantId, id, chart.ResultHandle, bytes, chart.X.Values.Count, truncated: false, containsPii: file.ContainsPii, ct);
        }
        catch
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await index.SetFailedAsync(run.Caller.TenantId, id, "PNG_NOT_STORED", limit.Token);
            throw;
        }

        return $"/v1/files/{id}";
    }
}
