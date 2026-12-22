using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tools;
using Microsoft.Extensions.AI;

namespace Colorfly.Agent.Core.AgentLoop;

/// <content>The tool calls of one step (E05 §3.2 steps 7-9).</content>
internal sealed partial class RunLoop
{
    /// <summary>Room in the context for the tool results of a run; a single larger result is made smaller.</summary>
    private const int ToolResultTokens = 4_000;

    private const int SmallSample = 5;

    private const string LastStepNote = "This is your last step: you cannot call a tool any more. Answer now with the results you have.";

    /// <summary>What every requested call came to, for the audit record.</summary>
    private readonly List<(string Name, string Outcome)> toolLog = [];

    private int toolCalls;
    private int toolResults;
    private bool tier3Allowed;
    private bool sqlUsed;
    private bool queryStepShown;

    /// <summary>Set when the newest results left a choice open.</summary>
    private IReadOnlyList<ClarificationChoice> choices = [];

    /// <summary>Every successful data query of the run, the newest last. The text of the model can be about any of them.</summary>
    private readonly List<Reading> readings = [];

    /// <summary>Files made in this run. They are sent behind the answer, whatever it is.</summary>
    private readonly List<ExportedFile> files = [];

    /// <summary>Files that background jobs make (E09 UC-EXP-02); the run waits for them before it ends.</summary>
    private readonly List<ExportedFile> pending = [];

    /// <summary>Background files that the run got told have failed; it says so.</summary>
    private int failedFiles;

    /// <summary>Background files that were not ready when the run stopped waiting; they come into the thread later.</summary>
    private int laterFiles;

    /// <summary>Title and column names of the files of generated SQL: words of the model, checked before a file is handed over.</summary>
    private readonly List<string> fileWords = [];

    /// <summary>True while a tool queries the tenant database, also after it was cancelled.</summary>
    public bool IsQuerying { get; private set; }

    /// <summary>Runs the calls and gives their results to the model. Gives an outcome when a call ends the run.</summary>
    private async Task<RunOutcome?> UseToolsAsync(ChatMessage message, List<FunctionCallContent> calls, CancellationToken ct)
    {
        correctsNow = false;
        choices = [];
        var results = new ToolResult?[calls.Count];
        var ready = new List<ReadyCall>();
        for (var i = 0; i < calls.Count; i++)
        {
            toolCalls++;
            var (tool, arguments, error) = CheckCall(calls[i], i, ready.Exists(other => other.Tool.Kind == ToolKind.Data));
            run.Journal.AddToolCall(NameOf(calls[i]), arguments);
            if (error is not null)
            {
                results[i] = ToolResult.Failure(error);
                // A field that does not exist, or a recipient that is not the user's own contact (AC-E15-04).
                if ((error.UnknownField ?? (error.Path == "/recipient" ? "recipient" : null)) is { } field)
                {
                    await AuditAsync("security.tool_args_rejected", AuditOutcome.Failed, new()
                    {
                        ["tool"] = tool!.Name,
                        ["field"] = FieldName().IsMatch(field) ? field : "(not a name)", // the model can write anything here
                    });
                }
            }
            else
            {
                ready.Add(new(i, tool!, arguments));
            }
        }

        // A question to the user ends the run, so nothing else of this step is run any more.
        if (ready.Find(call => call.Tool.Name == ToolNames.AskClarification) is { } question)
        {
            toolLog.Add((ToolNames.AskClarification, "ok"));
            return await AskAsync(question.Arguments);
        }

        // Names and definitions first and at the same time, then the one query, then files one after the other.
        await Task.WhenAll(ready.Where(call => call.Tool.Kind is not (ToolKind.Data or ToolKind.Output))
            .Select(async call => results[call.Index] = await ExecuteAsync(call.Tool, call.Arguments, ct)));
        foreach (var call in ready.Where(call => call.Tool.Kind == ToolKind.Data))
        {
            results[call.Index] = await QueryAsync(call.Tool, call.Arguments, ct);
        }

        foreach (var call in ready.Where(call => call.Tool.Kind == ToolKind.Output))
        {
            await EnterStepAsync(RunStep.Exporting, ct);
            results[call.Index] = await ExecuteAsync(call.Tool, call.Arguments, ct);
            if (results[call.Index] is { Error: null, Notice: { } notice })
            {
                await events.SendAsync(notice, userCt); // "Preparing a large file", at once (E09 UC-EXP-02 step 3)
            }

            await CloseStepAsync(ct);
        }

        var contents = new List<AIContent>(calls.Count);
        for (var i = 0; i < calls.Count; i++)
        {
            contents.Add(await NoteAsync(calls[i], results[i]!, ct));
        }

        // "How was this calculated?" ends the run with the explanation; no query has run for it (E08 UC-ANS-04).
        if (results.FirstOrDefault(result => result?.Explanation is not null) is { Explanation: { } explanation })
        {
            return await ExplainAsync(explanation);
        }

        // A card for the user ends the run: nothing is sent before the approval (E10 UC-DLV-00 step 9).
        if (results.FirstOrDefault(result => result is { Error: null, Confirmation: not null }) is { Confirmation: { } card })
        {
            return await ProposeAsync(card);
        }

        // The next call is the last one and may only answer (see CallModelAsync): the model is told why it has no tools.
        if (modelCalls == services.Limits.MaxIterations - 1 && readings.Count > 0)
        {
            contents.Add(new TextContent(LastStepNote));
        }

        // All results in one message, as the API asks for.
        Append(message, new(ChatRole.Tool, contents));
        return null;
    }

    private (ToolDefinition? Tool, JsonElement Arguments, ToolError? Error) CheckCall(FunctionCallContent call, int index, bool hasQuery)
    {
        var arguments = ArgumentsOf(call);
        if (index >= services.Limits.MaxParallel || toolCalls > services.Limits.MaxToolCalls)
        {
            return (null, arguments, new(
                ToolErrorCodes.ToolLimit, $"Not run: at most {services.Limits.MaxParallel} tool calls per step and {services.Limits.MaxToolCalls} per run."));
        }

        if (prompt.Tools.FirstOrDefault(tool => tool.Name == call.Name)?.Definition is not { } tool)
        {
            return (null, arguments, new(
                ToolErrorCodes.NotAvailable, "There is no such tool in this run.", null, [.. prompt.Tools.Select(t => t.Name)], Retryable: false));
        }

        if (call.Exception is not null)
        {
            return (tool, arguments, new(ToolErrorCodes.InvalidArguments, "The arguments are not a valid JSON object."));
        }

        var (value, error) = SchemaValidator.Check(tool.Schema, arguments);
        return (tool, value, error ?? tool switch
        {
            { Kind: ToolKind.Data } when hasQuery => new(
                ToolErrorCodes.OneDataQuery, "Only one data query per step. Look at the result of the first one, then decide."),
            { Name: ToolNames.RunGuardedSql } when !tier3Allowed => new(
                ToolErrorCodes.TierOrder, "First search the catalogue. SQL is only possible when that search has returned tier3Allowed = true."),
            { Name: ToolNames.AskClarification } when readings.Count > 0 => new(
                ToolErrorCodes.ClarificationLimit, "Data has already been read. Answer with it, or refuse.", retryable: false),

            // E05 §3.5, 6: the reply to a question goes on to an answer, not to the next question.
            { Name: ToolNames.AskClarification } when turn.Clarification is not null => new(
                ToolErrorCodes.ClarificationLimit,
                "The user has just answered your question: the text is their choice. Take it as meant and answer, or refuse.",
                retryable: false),
            _ => null,
        });
    }

    private async Task<ToolResult> QueryAsync(ToolDefinition tool, JsonElement arguments, CancellationToken ct)
    {
        sqlUsed |= tool.Name == ToolNames.RunGuardedSql;
        if (!queryStepShown)
        {
            await EnterStepAsync(RunStep.Querying, ct);
        }

        IsQuerying = true;
        var result = await ExecuteAsync(tool, arguments, ct);
        IsQuerying = false; // not in a finally: after an exception the runner asks for it
        if (!queryStepShown)
        {
            queryStepShown = true;
            await CloseStepAsync(ct);
        }

        return result;
    }

    private async Task<ToolResult> ExecuteAsync(ToolDefinition tool, JsonElement arguments, CancellationToken ct)
    {
        using var span = AgentTelemetry.Source.StartActivity("agent.tool");
        span?.SetTag("gen_ai.tool.name", tool.Name);
        ToolResult result;
        try
        {
            result = await services.Tools.BackendOf(tool.Name)
                .ExecuteAsync(new(run, arguments, turn.Text, today, language, lastQuery), ct);
        }
        catch (NotFoundException)
        {
            result = ToolResult.Failure(new(ToolErrorCodes.NotFound, "It does not exist or has expired.", retryable: false));
        }
        catch (TimeRangeException ex)
        {
            result = ToolResult.Failure(new(ToolErrorCodes.InvalidTimeRange, ex.Message));
        }

        // E07 E1 ends a run whose report or metric is too slow. One that has read data already can still answer with it,
        // which is what the user needs more than a second view of the same figures.
        catch (QueryFailedException ex) when (ex.Failure == QueryFailure.Timeout && readings.Count > 0)
        {
            IsQuerying = false;
            result = ToolResult.Failure(new(
                ToolErrorCodes.QueryTimeout, "This query took too long. Answer with the result you have already, and do not run another query.", retryable: false));
        }
        catch (Exception ex)
        {
            span?.SetTag("colorfly.tool.outcome", ex is OperationCanceledException ? "cancelled" : "failed").SetStatus(ActivityStatusCode.Error);
            throw;
        }

        span?.SetTag("colorfly.tool.outcome", result.Error?.Code ?? "ok");
        return result;
    }

    /// <summary>Takes over what the loop needs from a result, and writes it for the model.</summary>
    private async Task<FunctionResultContent> NoteAsync(FunctionCallContent call, ToolResult result, CancellationToken ct)
    {
        var name = NameOf(call);
        toolResults++;
        toolLog.Add((name.Length <= 64 ? name : name[..64], result.Error?.Code ?? "ok"));
        run.Journal.AddToolResult(name, ToolResultText.Summarize(result));
        if (result.Data is { Scope: null } unscoped && run.Scope is { } scope)
        {
            result = result with { Data = unscoped with { Scope = new(scope.Role, scope.UserCode, scope.Node) } };
        }

        if (result.Error is null)
        {
            if (name == ToolNames.SearchCatalogue)
            {
                tier3Allowed = result.Tier3Allowed;
            }

            if (result.Choices.Count > 1)
            {
                choices = result.Choices;
            }

            if (result.Data is not null)
            {
                await services.Results.SaveAnswerAsync(run.Caller, result.Data, ct); // for a file in this run or a later one
                readings.Add(new(result.Data, FinalResponse.DisplayOf(ArgumentsOf(call))));

                // A later follow-up of this run changes this query, not the one the run started with.
                lastQuery = new(run.ThreadId, lastQuery?.Version ?? 0, run.RunId, result.Data.Spec with { ResultHandle = result.Data.View.ResultHandle });
            }

            if (result.File is not null)
            {
                files.Add(result.File);
                if (result.File.Tier == 3)
                {
                    await NoteFileWordsAsync(call, result.File, ct);
                }
            }

            if (result.PendingFile is not null)
            {
                pending.Add(result.PendingFile);
                if (result.PendingFile.Tier == 3)
                {
                    await NoteFileWordsAsync(call, result.PendingFile, ct);
                }
            }
        }

        var text = ToolResultText.Write(result, toolResults);
        if (result.Data is null)
        {
            known.Add(text); // names, definitions and files can contain numbers
        }
        else if (services.Tokens.Estimate(text) > ToolResultTokens)
        {
            var small = await services.Results.GetModelViewAsync(run.Caller, result.Data.View.ResultHandle, SmallSample, ct);
            text = ToolResultText.Write(result with { Data = result.Data with { View = small } }, toolResults);
        }

        var content = new FunctionResultContent(call.CallId, text);
        if (result.Error is not null)
        {
            Llm.LlmCall.MarkError(content);
        }

        return content;
    }

    /// <summary>The file can be of a result of an earlier run, whose answer was never shown.</summary>
    private async Task NoteFileWordsAsync(FunctionCallContent call, ExportedFile file, CancellationToken ct)
    {
        fileWords.Add(file.Title);
        if (ArgumentsOf(call).TryGetProperty("resultHandle", out var handle) && handle.ValueKind == JsonValueKind.String
            && await services.Results.GetAnswerAsync(run.Caller, handle.GetString()!, ct) is { } source)
        {
            fileWords.AddRange(source.View.Columns.Select(column => column.Label));
        }
    }

    private Task<RunOutcome> AskAsync(JsonElement arguments) => AskAsync(
        arguments.GetProperty("question").GetString()!,
        [.. arguments.GetProperty("options").EnumerateArray().Select(option => new ClarificationChoice(
            option.GetProperty("label").GetString()!, option.GetProperty("value").GetString()!))],
        arguments.GetProperty("allowFreeText").GetBoolean());

    private static JsonElement ArgumentsOf(FunctionCallContent call) =>
        JsonSerializer.SerializeToElement(call.Arguments ?? new Dictionary<string, object?>());

    private static string NameOf(FunctionCallContent call) => call.Name is { Length: > 0 } name ? name : "unknown";

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]{0,39}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FieldName();

    /// <param name="Answer">The query and its stored result.</param>
    /// <param name="Display">The chart the call asked for; the final response can name another one.</param>
    private sealed record Reading(DataAnswer Answer, DisplayWish? Display)
    {
        /// <summary>The figures of the result, once they were needed.</summary>
        public ResultNumbers? Numbers { get; set; }
    }

    private sealed record ReadyCall(int Index, ToolDefinition Tool, JsonElement Arguments);
}
