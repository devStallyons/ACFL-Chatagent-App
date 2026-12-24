using System.Globalization;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Llm;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Text;
using Colorfly.Agent.Core.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Core.AgentLoop;

/// <summary>One run of the agent loop. Used once. The tool calls are in the other file.</summary>
/// <param name="services">The parts of the agent core.</param>
/// <param name="run">The run.</param>
/// <param name="turn">The question.</param>
/// <param name="events">Where the answer goes.</param>
/// <param name="logger">Log.</param>
/// <param name="userCt">
/// Cancelled when the user stops the run. An answer that is complete is sent under this token: the run deadline does not
/// cut it off half-way.
/// </param>
internal sealed partial class RunLoop(
    LoopServices services, RunContext run, UserTurn turn, IRunEventSink events, ILogger logger, CancellationToken userCt)
{
    private const int MaxOptions = 4;
    private const int MaxOptionLabel = 80;

    /// <summary>For one audit event, so that a database that hangs does not hold the run.</summary>
    private static readonly TimeSpan AuditTime = TimeSpan.FromSeconds(5);

    /// <summary>What a run that waits for a background file keeps of its deadline for the end of the answer.</summary>
    private static readonly TimeSpan DeadlineMargin = TimeSpan.FromSeconds(5);

    private readonly AgentData data = run.PinData(services.Files.Current);

    /// <summary>Taken once: a switch during the run does not change the model of its calls and records.</summary>
    private readonly string model = services.Models?.Current ?? services.Llm.ModelInUse;
    private readonly DateOnly today = IndiaTime.DateOf(run.AsOf ?? services.Time.GetUtcNow());

    /// <summary>What was said before; its numbers may be repeated without data.</summary>
    private readonly List<string> known = [turn.Text];

    private ReplyLanguage language;
    private LastQuerySpec? lastQuery;
    private Prompt prompt = null!;
    private AIContent? lastCached;
    private RunStep? openStep;

    private int modelCalls;
    private int usedInputTokens;
    private int nextInputTokens;

    private bool canReadData;
    private bool reissued;
    private bool askedForData;
    private bool askedForChoices;

    /// <summary>A text that was sent back, and how many tools had been called then.</summary>
    private (FinalResponse Final, int Tools)? sentBack;
    private bool corrected;
    private bool reordered;
    private bool correctsNow;
    private bool explained;
    private int historyLeft;
    private int droppedTurns;
    private RunOutcome? outcome;

    private LanguageTexts Texts => data.TextsOf(language);

    public async Task<RunOutcome> RunAsync(CancellationToken ct)
    {
        try
        {
            return await RunCoreAsync(ct);
        }
        finally
        {
            // A run that ends before it waits for its background files (cancelled, failed) leaves them to the thread [DR-0125].
            if (pending.Count > 0 && services.PendingExports is { } exports)
            {
                await exports.ReleaseAsync(run, [.. pending]);
                pending.Clear();
            }
        }
    }

    private async Task<RunOutcome> RunCoreAsync(CancellationToken ct)
    {
        language = LanguageDetector.Detect(turn.Text, run.Caller.Tenant.Settings, data.HinglishWords);
        await EnterStepAsync(RunStep.Understanding, ct);
        await PrepareAsync(ct);

        while (CanCallModel(0))
        {
            var reply = await CallModelAsync(ct);
            var message = reply.Messages.LastOrDefault(m => m.Role == ChatRole.Assistant) ?? new ChatMessage(ChatRole.Assistant, []);
            var calls = message.Contents.OfType<FunctionCallContent>().ToList();
            if (reply.FinishReason == StopReasons.Refusal)
            {
                return outcome = await RefuseAsync("model_safety", Texts.Refusals.Get("model_safety"));
            }

            if (reply.FinishReason == ChatFinishReason.Length)
            {
                // A cut-off tool call is never run. The same request is sent once more; the cut-off text is dropped.
                if (calls.Count > 0 && TryReissue())
                {
                    continue;
                }

                break;
            }

            if (calls.Count > 0)
            {
                if (await UseToolsAsync(message, calls, ct) is { } ended)
                {
                    return outcome = ended;
                }

                continue;
            }

            if (reply.FinishReason != ChatFinishReason.Stop)
            {
                throw new RunFailedException(RunErrorCode.Internal, "the model stopped for an unexpected reason");
            }

            var final = FinalResponse.Parse(string.Concat(message.Contents.OfType<TextContent>().Select(content => content.Text)), data.FinalResponseSchema, out var problem);
            if (final is null)
            {
                LogFinalRejected(problem);
                if (TryFixFinal(message, problem))
                {
                    continue;
                }

                break;
            }

            if (await FinishAsync(message, final, ct) is { } done)
            {
                return outcome = done;
            }
        }

        return outcome = await GiveUpAsync();
    }

    /// <summary>One audit record about how the loop worked (FR-AUD-001). Never throws.</summary>
    public Task WriteSummaryAsync(string? error)
    {
        var (_, inputTokens, outputTokens) = run.Journal.Read();
        var payload = new Dictionary<string, object?>
        {
            ["outcome"] = outcome is null ? null : RunOutcomes.NameOf(outcome.Kind),
            ["tier"] = outcome?.Tier,
            ["refusalCategory"] = run.Journal.RefusalCategory,
            ["error"] = error,
            ["iterations"] = modelCalls,
            ["tools"] = toolLog.Select(call => new { name = call.Name, outcome = call.Outcome }).ToList(),
            ["inputTokens"] = inputTokens,
            ["outputTokens"] = outputTokens,
            ["model"] = model,
            ["promptVersion"] = data.PromptVersion,
            ["toolManifestVersion"] = data.ToolManifestVersion,
            ["catalogueVersion"] = data.CatalogueVersion,
            ["replyLanguage"] = ReplyLanguages.TagOf(language),
        };
        if (explained)
        {
            payload["explain"] = true; // E08 UC-ANS-04 postcondition
        }

        if (droppedTurns > 0)
        {
            payload["droppedTurnsDuringRun"] = droppedTurns;
        }

        return AuditAsync("agent.run", error is null ? AuditOutcome.Succeeded : AuditOutcome.Failed, payload);
    }

    private async Task PrepareAsync(CancellationToken ct)
    {
        var tools = services.Tools.For(run.Caller, data.Tools);
        canReadData = tools.Any(tool => tool.Kind == ToolKind.Data);
        if (canReadData)
        {
            services.DataDates?.Start(run, ct);
        }
        var prefixTokens = services.Tokens.Estimate(PromptAssembler.PrefixText(data, tools));
        var disabled = services.CatalogueNotes is { } notes ? await notes.DisabledEntriesAsync(run.Caller.Tenant.TenantId, ct) : [];
        var contextTokens = services.Tokens.Estimate(PromptAssembler.RunContextText(data, run.Caller, run.Scope, today, language, lastQuery: null, canReadData, disabled));

        var memory = await services.Memory.BuildContextAsync(
            run.Caller, run.ThreadId, turn.Text, prefixTokens + contextTokens + ToolResultTokens, ct);
        if (memory.IsOverBudget)
        {
            await AuditAsync("context_overflow", AuditOutcome.Failed, new()
            {
                ["estimatedTokens"] = memory.EstimatedTokens,
                ["budgetTokens"] = memory.BudgetTokens,
                ["droppedTurns"] = memory.DroppedTurns,
            });
            throw new RunFailedException(RunErrorCode.Internal, "the request does not fit into the input budget");
        }

        // A tapped choice answers the newest turn, which asked back.
        if (turn.Clarification?.OptionId is not null && memory.Turns.Count > 0)
        {
            language = LanguageDetector.DetectChoice(
                turn.Text, [memory.Turns[^1].UserText, memory.Turns[^1].AssistantText], run.Caller.Tenant.Settings, data.HinglishWords);
        }

        lastQuery = memory.LastQuery;
        var runContext = PromptAssembler.RunContextText(data, run.Caller, run.Scope, today, language, lastQuery, canReadData, disabled);
        prompt = PromptAssembler.Build(data, tools, memory, runContext, turn.Text);
        historyLeft = prompt.HistoryMessages;
        nextInputTokens = memory.EstimatedTokens - ToolResultTokens;

        known.Add(runContext);
        known.Add(memory.SummaryText ?? "");
        known.AddRange(memory.Turns.SelectMany(t => new[] { t.UserText, PiiTokens.Blank(t.AssistantText), t.InterpretationText ?? "" }));
    }

    // ---- Model calls ----

    private bool CanCallModel(int moreTokens)
    {
        if (modelCalls < services.Limits.MaxIterations)
        {
            DropOldestTurns(moreTokens);
        }

        var next = nextInputTokens + moreTokens;
        return modelCalls < services.Limits.MaxIterations
            && next <= services.Limits.MaxInputTokensPerCall
            && usedInputTokens + next <= services.Limits.MaxInputTokensPerRun;
    }

    /// <summary>
    /// BR-CONV-E04-08 before every call, not only before the first: when the tool results of the run no longer fit, the
    /// oldest earlier turns leave the request, never the summary, the last query or the question. In a long thread they
    /// filled the room, and a run ended after two or three tool calls (Hindi long-chat run 2026-12-18). They are plain
    /// text of earlier runs, so no thinking of this run changes.
    /// </summary>
    private void DropOldestTurns(int moreTokens)
    {
        while (historyLeft > 0 && nextInputTokens + moreTokens > services.Limits.MaxInputTokensPerCall)
        {
            var at = prompt.HistoryAt;
            nextInputTokens -= TokensOf(prompt.Messages[at]) + TokensOf(prompt.Messages[at + 1]);
            prompt.Messages.RemoveRange(at, 2);
            historyLeft -= 2;
            droppedTurns++;
        }
    }

    /// <summary>True during the last call that the limit allows; <see cref="modelCalls"/> counts it already.</summary>
    private bool IsLastCall => modelCalls >= services.Limits.MaxIterations;

    private bool TryReissue()
    {
        var first = !reissued;
        reissued = true;
        return first;
    }

    private async Task<ChatResponse> CallModelAsync(CancellationToken ct)
    {
        modelCalls++;
        var effort = services.Llm.Effort;
        var call = new LlmCall(
            run,
            correctsNow ? LlmPurpose.Regenerate : LlmPurpose.Loop,
            modelCalls,
            correctsNow ? effort.Regenerate : sqlUsed ? effort.AfterSql : effort.Loop,
            prompt.PrefixHash)
        {
            Model = model,
        };

        // The breakpoint behind the newest block moves on; those in the prefix and the history stay.
        if (lastCached is not null)
        {
            LlmCall.UnmarkCached(lastCached);
        }

        lastCached = prompt.Messages[^1].Contents[^1];
        LlmCall.MarkCached(lastCached);

        // E05 §3.2 9a allows six calls. When the last one comes after data was read, it may only answer: a model that
        // queries the same thing in other ways would otherwise end the run without an answer.
        var options = new ChatOptions
        {
            Tools = [.. prompt.Tools],
            ToolMode = IsLastCall && readings.Count > 0 ? ChatToolMode.None : ChatToolMode.Auto,
            ResponseFormat = ChatResponseFormat.ForJsonSchema(data.FinalResponseWireSchema, "final_response"),
            MaxOutputTokens = services.Llm.MaxTokens,
        };
        call.AttachTo(options);
        try
        {
            return await services.Model.GetResponseAsync(prompt.Messages, options, ct);
        }
        finally
        {
            usedInputTokens += call.Usage?.TotalInput ?? nextInputTokens;
            if (call.Usage is { } usage)
            {
                run.Journal.AddTokens(usage.TotalInput, usage.Output);
            }
        }
    }

    /// <summary>Adds messages behind the conversation. Earlier ones never change, or the thinking of the model becomes invalid.</summary>
    private void Append(ChatMessage reply, ChatMessage next)
    {
        prompt.Messages.Add(reply);
        prompt.Messages.Add(next);
        nextInputTokens += TokensOf(reply) + TokensOf(next);
    }

    private int TokensOf(ChatMessage message) => message.Contents.Sum(content => content switch
    {
        TextContent text => services.Tokens.Estimate(text.Text),
        TextReasoningContent thinking => services.Tokens.Estimate(thinking.Text) + services.Tokens.Estimate(thinking.ProtectedData),
        FunctionCallContent call => services.Tokens.Estimate(call.Name) + services.Tokens.Estimate(ArgumentsOf(call).GetRawText()),
        FunctionResultContent result => services.Tokens.Estimate(result.Result as string),
        _ => 0,
    });

    // ---- Ends of a run ----

    /// <summary>Checks and sends the final text. Null when the model has to write it again.</summary>
    private async Task<RunOutcome?> FinishAsync(ChatMessage message, FinalResponse final, CancellationToken ct)
    {
        string?[] words = [final.Text, final.Display?.X, final.Display?.Series, .. final.Display?.Y ?? []];
        if (FindLeak(words.OfType<string>()) is { } hit)
        {
            return await BlockAsync(hit);
        }

        if (final.Type == FinalResponse.Answer && readings.Count > 0)
        {
            return await AnswerAsync(message, final, ct);
        }

        // Sent back and written again without any tool: the first text stands. Asked to send the same one, Haiku once wrote
        // only "placeholder" (sty_bsb run 2026-12-17).
        if (final.Type == FinalResponse.Answer && sentBack is { } first && toolLog.Count == first.Tools)
        {
            final = first.Final;
        }

        // An answer that used no tool at all is often only the announcement of one ("I'll look up ..."): Haiku ends its
        // turn there. It is sent back once; the second time it stands, because some answers need no data.
        if (final.Type == FinalResponse.Answer && toolLog.Count == 0 && files.Count + pending.Count == 0 && canReadData && TryAskForData(message, final))
        {
            return null;
        }

        // A question in the text after a lookup names choices that the user cannot tap (E05 §3.5).
        if (final.Type == FinalResponse.Answer && files.Count + pending.Count == 0 && turn.Clarification is null && final.Text.Contains('?', StringComparison.Ordinal)
            && toolLog.Contains((ToolNames.LookupValues, "ok")) && TryAskForChoices(message, final))
        {
            return null;
        }

        // There is no data behind this text, so figures in it can only be made up. Those of a file are known.
        var text = OutputGuard.RemoveSql(final.Text, run.Caller);
        var invented = NarrativeChecker.FindInvented(PiiTokens.Blank(text), known); // a token holds no figure
        if (invented.Count > 0)
        {
            LogUnmatched(invented);
            if (TryCorrect(message, invented))
            {
                return null;
            }

            await AuditAsync("agent.number_check_failed", AuditOutcome.Failed, new() { ["unmatched"] = invented.Count, ["withData"] = false });
        }

        if (files.Count + pending.Count > 0 && final.Type != FinalResponse.Refusal)
        {
            return await HandOverAsync(invented.Count > 0 ? "" : text);
        }

        if (invented.Count > 0 || text.Length == 0)
        {
            return await RefuseAsync("unsupported", Texts.Refusals.Get("no_figures"));
        }

        if (final.Type == FinalResponse.Refusal)
        {
            return await RefuseAsync(final.RefusalCategory ?? "unsupported", text);
        }

        await CloseStepAsync(userCt);
        await SendTextAsync(text);
        return new(RunOutcomeKind.Answered, Tier: null);
    }

    private async Task<RunOutcome?> AnswerAsync(ChatMessage message, FinalResponse final, CancellationToken ct)
    {
        var reading = await ChooseAsync(final, ct);
        var result = reading.Answer;
        var line = InterpretationBuilder.Build(result, run.Caller, today, services.Interpretation.StaleAfterDays, Texts.Interpretation, language);

        // The purpose of a Tier 3 query and the names of its columns are words of the model. They head the table, the
        // chart and the columns of a file.
        IEnumerable<string> columns = result.Spec.Tier == 3 ? result.View.Columns.Select(column => column.Label) : [];
        if (FindLeak([line.Text, line.SpecSummary.Title, .. line.SpecSummary.Measures, .. columns, .. fileWords]) is { } hit)
        {
            return await BlockAsync(hit);
        }

        // Without figures the composer writes a fixed sentence, so there is no text to check.
        var text = result.IsEmpty ? "" : OutputGuard.RemoveSql(final.Text, run.Caller);
        NoticePart? notice = null;
        if (text.Length > 0)
        {
            // A text can compare the results of several queries, so a figure may come from any of them. Numbers in the name
            // of a column ("older than 25 days") and the user's own ones ("more than 100") are not figures of the result.
            var stated = string.Join(
                ' ',
                files.Select(file => $"{file.Part.FileName} {file.Part.RowCount} {file.RetentionDays}")
                    .Concat(readings.SelectMany(each => each.Answer.View.Columns.Select(column => column.Label)))
                    .Prepend(turn.Text)
                    .Prepend(line.Text));
            var unsupported = NarrativeChecker.FindUnsupported(PiiTokens.Blank(text), await NumbersOfAsync(readings, ct), result.Spec, stated);
            if (unsupported.Count > 0)
            {
                LogUnmatched(unsupported);
                if (TryCorrect(message, unsupported))
                {
                    return null;
                }

                await AuditAsync("agent.number_check_failed", AuditOutcome.Failed, new() { ["unmatched"] = unsupported.Count, ["withData"] = true });
                notice = new(NoticeLevel.Info, NoticeCode.NumberCheckFallback, Texts.Notices.Get("number_check"));
            }
            else if (RankingCheck.FindMisplaced(text, result.Spec, result.View) is { Count: > 0 } misplaced && TryReorder(message, misplaced))
            {
                return null;
            }
        }

        await EnterStepAsync(RunStep.Composing, userCt);
        await services.Composer.ComposeAsync(
            new(run, result, line, notice is null && text.Length > 0 ? text : null, notice, final.Display ?? reading.Display, language), events, userCt);

        // Once the answer is out (E05 §3.2 step 15): a run that is stopped while it composes leaves no query behind.
        await services.Queries.SaveAsync(run, result.Spec with { ResultHandle = result.View.ResultHandle }, result.Patched, userCt);
        await AwaitPendingAsync();
        await SendFilesAsync();
        await CloseStepAsync(userCt);
        run.Journal.AnsweredSpec = result.Spec;
        return new(RunOutcomeKind.Answered, result.Spec.Tier);
    }

    /// <summary>Ends a run that has made a file of an earlier answer. An empty text becomes a fixed one.</summary>
    private async Task<RunOutcome> HandOverAsync(string text)
    {
        if (FindLeak(fileWords) is { } hit)
        {
            return await BlockAsync(hit);
        }

        await AwaitPendingAsync();
        await EnterStepAsync(RunStep.Composing, userCt);
        if (files.Exists(file => file.Tier == 3))
        {
            await events.SendAsync(new NoticePart(NoticeLevel.Warning, NoticeCode.Tier3Unverified, Texts.Notices.Get("tier3")), userCt);
        }

        if (text.Length == 0 && files.Count == 0 && laterFiles > 0)
        {
            // Only background files that are not ready yet: that they come later is the text.
            text = Texts.Notices.Get("export_later");
            laterFiles = 0;
        }

        // Only failed background files: their notice says it all (UC-EXP-02 E1), there is no "Your file is ready."
        if (text.Length > 0 || files.Count > 0 || failedFiles == 0)
        {
            await SendTextAsync(text.Length > 0 ? text : Texts.Notices.Get("export_ready"));
        }
        await SendFilesAsync();
        await CloseStepAsync(userCt);
        return new(RunOutcomeKind.Answered, Tier: null);
    }

    private async Task SendFilesAsync()
    {
        foreach (var file in files)
        {
            await events.SendAsync(file.Part, userCt);
            if (file.Part.Truncated == true)
            {
                var rows = IndianFormatter.Number(file.Part.RowCount ?? 0);
                await events.SendAsync(new NoticePart(NoticeLevel.Warning, NoticeCode.Truncated, Texts.Notices.Fill("export_truncated", ("rows", rows))), userCt);
            }
        }

        // E09 UC-EXP-02 E1 and 5a. The contract has no code of its own for these: they belong to the queued export.
        for (; failedFiles > 0; failedFiles--)
        {
            await events.SendAsync(new NoticePart(NoticeLevel.Warning, NoticeCode.ExportQueued, Texts.Notices.Get("export_failed")), userCt);
        }

        for (; laterFiles > 0; laterFiles--)
        {
            await events.SendAsync(new NoticePart(NoticeLevel.Info, NoticeCode.ExportQueued, Texts.Notices.Get("export_later")), userCt);
        }
    }

    /// <summary>
    /// Waits for the files of background jobs, inside the step "exporting" (E09 UC-EXP-02 step 5): at most
    /// <c>Exports:InlineWaitSeconds</c>, and never past the deadline of the run. Heartbeats keep the stream open meanwhile.
    /// </summary>
    private async Task AwaitPendingAsync()
    {
        if (pending.Count == 0)
        {
            return;
        }

        var waiting = pending.ToList();
        pending.Clear();
        if (services.PendingExports is not { } exports)
        {
            laterFiles += waiting.Count;
            return;
        }

        await EnterStepAsync(RunStep.Exporting, userCt);
        var left = run.StartedAt.AddSeconds(services.Limits.RunDeadlineSeconds) - services.Time.GetUtcNow() - DeadlineMargin;
        foreach (var outcome in await exports.WaitAsync(run, waiting, left > TimeSpan.Zero ? left : TimeSpan.Zero, userCt))
        {
            if (outcome.Ready is { } ready)
            {
                files.Add(ready);
            }
            else if (outcome.Failed)
            {
                failedFiles++;
            }
            else
            {
                laterFiles++;
            }
        }
    }

    /// <summary>
    /// The result that the text is about: the table, the chart and the interpretation line have to show the same one. The
    /// model can name it. Otherwise it is the one with the most figures of the text, and the newest of several.
    /// </summary>
    private async Task<Reading> ChooseAsync(FinalResponse final, CancellationToken ct)
    {
        if (readings.Find(reading => reading.Answer.View.ResultHandle == final.ResultHandle) is { } named)
        {
            return named;
        }

        var best = readings[^1];
        var missing = int.MaxValue;
        for (var i = readings.Count - 1; i >= 0 && readings.Count > 1 && missing > 0; i--)
        {
            var count = NarrativeChecker.FindUnsupported(PiiTokens.Blank(final.Text), await NumbersOfAsync([readings[i]], ct), readings[i].Answer.Spec, "").Count;
            if (count < missing)
            {
                (best, missing) = (readings[i], count);
            }
        }

        return best;
    }

    private async Task<IReadOnlyList<ResultNumbers>> NumbersOfAsync(IReadOnlyList<Reading> sources, CancellationToken ct)
    {
        foreach (var reading in sources.Where(reading => reading.Numbers is null))
        {
            reading.Numbers = await ResultNumbers.ReadAsync(
                await services.Results.OpenReaderAsync(run.Caller, reading.Answer.View.ResultHandle, ct), reading.Answer.Spec, ct);
        }

        return [.. sources.Select(reading => reading.Numbers!)];
    }

    /// <summary>
    /// Sends a final response that breaks its schema back once, with the rule it broke. The same request again gave the same
    /// response (Hindi long-chat run 2026-12-18, #53).
    /// </summary>
    private bool TryFixFinal(ChatMessage message, string problem)
    {
        var feedback = new ChatMessage(
            ChatRole.User,
            $"<final_response_check>\nYour final response does not match its schema: {problem}.\n"
            + "Send the final response again, complete and with a text for the user.\n</final_response_check>");
        if (!TryReissue() || !CanCallModel(TokensOf(message) + TokensOf(feedback)))
        {
            return false;
        }

        Append(message, feedback);
        return true;
    }

    /// <summary>Asks the model once to write the text again. False when there is no second chance or no room for one.</summary>
    private bool TryCorrect(ChatMessage message, IReadOnlyList<string> wrong)
    {
        var feedback = new ChatMessage(
            ChatRole.User,
            $"<number_check>\nThese numbers in your answer are not supported by a tool result of this run: {string.Join("; ", wrong.Take(20))}.\n"
            + (wrong.Any(NarrativeChecker.IsMisgrouped)
                ? "Some of them have commas in the wrong place. Group digits the Indian way, such as 1,23,456, and put no comma in an amount below 1,000 lakh or crore, such as ₹100.66 crore.\n"
                : "")
            + "Write the final response again. Use only figures from the tool results, or leave the figures out.\n</number_check>");
        if (corrected || !CanCallModel(TokensOf(message) + TokensOf(feedback)))
        {
            return false;
        }

        corrected = correctsNow = true;
        Append(message, feedback);
        return true;
    }

    /// <summary>Asks the model once to write a ranking again whose list skips or moves rows. The second text stands.</summary>
    private bool TryReorder(ChatMessage message, IReadOnlyList<string> misplaced)
    {
        var feedback = new ChatMessage(
            ChatRole.User,
            $"<ranking_order>\nThe list in your answer does not follow the order of the result: {string.Join("; ", misplaced.Take(10))}.\n"
            + "Write the final response again. In a ranking, put every row you name in the list, in the order of the result, and name no row outside it.\n</ranking_order>");
        if (reordered || !CanCallModel(TokensOf(message) + TokensOf(feedback)))
        {
            return false;
        }

        reordered = correctsNow = true;
        Append(message, feedback);
        return true;
    }

    /// <summary>Sends an answer without any tool call back once, so that the model reads the data it announced.</summary>
    private bool TryAskForData(ChatMessage message, FinalResponse final)
    {
        var feedback = new ChatMessage(
            ChatRole.User,
            "<no_data_read>\nYour final response is an answer, but no tool was called in this run, so it rests on no data.\n"
            + "If the question needs figures, call the right tool now and answer from its result; do not announce a lookup.\n"
            + "If it needs no data, send the same final response again.\n</no_data_read>");
        if (askedForData || !CanCallModel(TokensOf(message) + TokensOf(feedback)))
        {
            return false;
        }

        askedForData = true;
        sentBack = (final, toolLog.Count);
        Append(message, feedback);
        return true;
    }

    /// <summary>Sends an answer that asks the user to choose in its text back once, so that the choices can be tapped.</summary>
    private bool TryAskForChoices(ChatMessage message, FinalResponse final)
    {
        var feedback = new ChatMessage(
            ChatRole.User,
            "<ask_with_choices>\nYour final response asks the user a question in its text, so there is nothing to tap.\n"
            + "If the user has to choose, call ask_clarification with the choices from the tool results.\n"
            + "Otherwise send the same final response again.\n</ask_with_choices>");
        if (askedForChoices || !CanCallModel(TokensOf(message) + TokensOf(feedback)))
        {
            return false;
        }

        askedForChoices = true;
        sentBack = (final, toolLog.Count);
        Append(message, feedback);
        return true;
    }

    /// <summary>The limits are reached: the model is not called again (E05 §3.2, 9a).</summary>
    private async Task<RunOutcome> GiveUpAsync()
    {
        await AuditAsync("agent.loop_limit", AuditOutcome.Failed, new()
        {
            ["iterations"] = modelCalls,
            ["lastTool"] = toolLog.Count > 0 ? toolLog[^1].Name : null,
        });
        if (files.Count + pending.Count > 0)
        {
            return await HandOverAsync("");
        }

        return readings.Count == 0 && choices.Count > 1
            ? await AskAsync(Texts.Refusals.Get("choose"), choices, allowFreeText: true)
            : await RefuseAsync("loop_limit", Texts.Refusals.Get("loop_limit"));
    }

    private async Task<RunOutcome> AskAsync(string question, IReadOnlyList<ClarificationChoice> options, bool allowFreeText)
    {
        if (FindLeak([question, .. options.SelectMany(option => new[] { option.Label, option.Value })]) is { } hit)
        {
            return await BlockAsync(hit);
        }

        // The labels are words of the model: the user sees values or masks, never a token (E15 FR-SEC-004 step 8).
        if (events is PiiTextSink pii && options.Any(option => PiiTokens.HasAny(option.Label)))
        {
            var labels = new List<ClarificationChoice>(options.Count);
            foreach (var option in options)
            {
                labels.Add(option with { Label = await pii.DisplayOfAsync(option.Label, userCt) });
            }

            options = labels;
        }

        // The app sends the label of the choice back, so two equal ones could not be told apart.
        var shown = options.Select(option => option.Label.Length <= MaxOptionLabel ? option.Label : option.Label[..(MaxOptionLabel - 1)] + "…")
            .Distinct(StringComparer.Ordinal)
            .Take(MaxOptions)
            .Select((label, index) => new ClarificationOption(string.Create(CultureInfo.InvariantCulture, $"o{index + 1}"), label))
            .ToList();
        await CloseStepAsync(userCt);
        var messageId = await SendTextAsync(question);
        await events.SendAsync(
            new ClarificationPart("cl_" + Crockford32.Random(26), messageId, question, shown, allowFreeText || shown.Count == 0), userCt);
        return new(RunOutcomeKind.Clarified, Tier: null);
    }

    /// <summary>
    /// Sends "how was this calculated?" (E08 §3.3): the interpretation line of the stored answer again, a text about its
    /// source and, for a role in <c>showSqlToRoles</c>, the SQL of a Tier 3 answer. Without an earlier answer only one
    /// sentence (3a).
    /// </summary>
    private async Task<RunOutcome> ExplainAsync(Explanation explanation)
    {
        explained = true;
        var texts = new NoticeTexts(Texts.Notices, language);
        var (text, sql) = ExplanationWriter.Write(explanation, texts, SqlDisplay.MayShow(run.Caller));
        if (explanation.Spec is null)
        {
            await CloseStepAsync(userCt);
            await SendTextAsync(text);
            return new(RunOutcomeKind.Answered, Tier: null);
        }

        // The purpose of a Tier 3 query and the labels of the line are words that the guard checks, as for an answer.
        var line = explanation.Answer is { } answer
            ? InterpretationBuilder.Build(answer, run.Caller, today, services.Interpretation.StaleAfterDays, Texts.Interpretation, language)
            : null;
        string[] words = line is null ? [text] : [text, line.Text, line.SpecSummary.Title, .. line.SpecSummary.Measures];
        if (FindLeak(words) is { } hit)
        {
            return await BlockAsync(hit);
        }

        await EnterStepAsync(RunStep.Composing, userCt);
        if (line is not null)
        {
            await events.SendAsync(line, userCt);
        }

        await SendTextAsync(text);
        if (sql is not null)
        {
            await SendTextAsync(sql);
        }

        await CloseStepAsync(userCt);
        return new(RunOutcomeKind.Answered, Tier: null);
    }

    private async Task<RunOutcome> ProposeAsync(ConfirmationPart card)
    {
        await CloseStepAsync(userCt);
        await SendTextAsync(card.Summary);
        await events.SendAsync(card, userCt);
        return new(RunOutcomeKind.Proposed, Tier: null);
    }

    private async Task<RunOutcome> RefuseAsync(string category, string text)
    {
        run.Journal.RefusalCategory = category;
        await AuditAsync("agent.refusal", AuditOutcome.Succeeded, new() { ["category"] = category });
        if (category == "outside_scope")
        {
            // Without the name the user gave: it belongs to somebody else's area.
            await AuditAsync("security.scope_refusal", AuditOutcome.Succeeded, new()
            {
                ["role"] = run.Caller.Role,
                ["scopeFingerprint"] = run.Scope?.Fingerprint,
            });
        }

        await CloseStepAsync(userCt);
        await SendTextAsync(text);
        return new(RunOutcomeKind.Refused, Tier: null);
    }

    private GuardHit? FindLeak(IEnumerable<string> texts) => services.Guard.Find(texts, data, run.Caller.Tenant);

    private async Task<RunOutcome> BlockAsync(GuardHit hit)
    {
        LogBlocked(hit.EventType, hit.RuleId);
        await AuditAsync(hit.EventType, AuditOutcome.Failed, new()
        {
            ["rule"] = hit.RuleId,
            ["severity"] = hit.EventType == OutputGuard.CanaryLeak ? "high" : "medium",
        });
        return await RefuseAsync("output_guard", Texts.Refusals.Get("output_guard"));
    }

    // ---- Events and audit ----

    private Task<string> SendTextAsync(string text) => events.SendTextAsync(TextChunks.Of(text, userCt), userCt);

    private async Task EnterStepAsync(RunStep step, CancellationToken ct)
    {
        await CloseStepAsync(ct);
        await events.StartStepAsync(step, ct);
        openStep = step;
    }

    private async Task CloseStepAsync(CancellationToken ct)
    {
        if (openStep is { } step)
        {
            openStep = null;
            await events.FinishStepAsync(step, ct);
        }
    }

    /// <summary>Never throws: the API refuses to finish a run that has no audit record of its own.</summary>
    private async Task AuditAsync(string type, AuditOutcome result, Dictionary<string, object?> payload)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(userCt);
        limit.CancelAfter(AuditTime);
        try
        {
            await services.Audit.WriteEventAsync(
                new AuditEvent(type, run.Caller.UserId, result) { TenantId = run.Caller.TenantId, RunId = run.RunId.Value, Payload = payload },
                limit.Token);
        }
        catch (Exception ex) when (ex is AuditWriteException or OperationCanceledException)
        {
            LogNotAudited(type, ex.GetType().Name);
        }
    }

    [LoggerMessage(EventId = 5001, EventName = "agent.text_blocked", Level = LogLevel.Warning, Message = "The output guard blocked a text: {type}, rule {rule}")]
    private partial void LogBlocked(string type, string rule);

    [LoggerMessage(EventId = 5002, EventName = "agent.not_audited", Level = LogLevel.Error, Message = "The audit event {type} was not written: {error}")]
    private partial void LogNotAudited(string type, string error);

    // Figures of the model may be business figures: Debug only, which Development turns on. The audit keeps the count (E05 §9).
    [LoggerMessage(EventId = 5010, EventName = "agent.number_check_unmatched", Level = LogLevel.Debug, Message = "The number check found numbers without support: {numbers}")]
    private partial void LogUnmatched(IReadOnlyList<string> numbers);

    [LoggerMessage(EventId = 5011, EventName = "agent.final_rejected", Level = LogLevel.Information, Message = "The final response broke its schema: {problem}")]
    private partial void LogFinalRejected(string problem);
}
