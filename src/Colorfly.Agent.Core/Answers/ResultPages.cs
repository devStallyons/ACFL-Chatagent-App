using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Answers;

/// <summary>
/// The rows of a stored result page by page, in the shape of <c>colorfly.table</c> (UC-ANS-03, FR-ANS-002). The pages are
/// read from the stored result; nothing is queried again. Masking follows the request, not the run that made the result.
/// </summary>
/// <param name="results">The stored results.</param>
/// <param name="files">Texts of the notes; null while the agent core is off, and then there are no results either.</param>
public sealed class ResultPages(IResultStore results, IAgentDataSource? files)
{
    /// <summary>The page of a result.</summary>
    /// <param name="caller">Owner of the result.</param>
    /// <param name="handle">The handle.</param>
    /// <param name="page">From 1.</param>
    /// <param name="size">1 to <see cref="IResultStore.MaxPageSize"/>.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The rows of the page; none behind the last one.</returns>
    /// <exception cref="NotFoundException">Unknown, expired or not one of the caller.</exception>
    public async Task<TablePart> ReadAsync(TenantUserContext caller, string handle, int page, int size, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, IResultStore.MaxPageSize);
        var answer = files is null ? null : await results.GetAnswerAsync(caller, handle, ct);
        if (answer is null || files is null)
        {
            throw new NotFoundException(RefTypes.Result);
        }

        var offset = (int)Math.Min((long)(page - 1) * size, int.MaxValue);
        var rows = await results.GetPageAsync(caller, handle, offset, size, ct);

        // The language of the question is not stored with the result; its labels are in it.
        var language = answer.Labels.Title.Any(letter => letter is >= 'ऀ' and <= 'ॿ') ? ReplyLanguage.Hindi : ReplyLanguage.English;
        var words = files.Current.TextsOf(language);
        var texts = new NoticeTexts(words.Notices, language);
        var title = InterpretationBuilder.TitleOf(answer, words.Interpretation);
        return new TableBuilder(answer, texts, Privacy.PiiMasker.SeesPii(caller)).Build(rows, answer.Covered is { } period ? $"{title}, {texts.Period(period.From, period.To)}" : title, offset).Table;
    }
}
