using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Llm;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Scope;
using Colorfly.Agent.Core.Tools;
using Microsoft.Extensions.AI;

namespace Colorfly.Agent.Core.AgentLoop;

/// <summary>The start of the conversation with the model for one run. The loop only adds messages behind it.</summary>
/// <param name="Messages">System prompt, memory, run context and question.</param>
/// <param name="Tools">What the model is offered.</param>
/// <param name="PrefixHash">SHA-256 over tools, answer schema and system prompt, in hex: the same for every tenant with these tools (FR-AGT-003).</param>
/// <param name="HistoryAt">Index of the first message of the earlier turns: a question and an answer each.</param>
/// <param name="HistoryMessages">Messages of the earlier turns.</param>
internal sealed record Prompt(List<ChatMessage> Messages, IReadOnlyList<ToolDeclaration> Tools, string PrefixHash, int HistoryAt, int HistoryMessages);

/// <summary>
/// Builds the request in the order in which it is cached (E05 §3.1): tools and system prompt, which hold nothing about a
/// tenant, a user or a date; then the memory of the thread; then what changes with every run.
/// </summary>
internal static class PromptAssembler
{
    /// <summary>The cached part without the messages, for the token estimate.</summary>
    public static string PrefixText(AgentData data, IReadOnlyList<ToolDefinition> tools)
    {
        var text = new StringBuilder();
        foreach (var tool in tools)
        {
            text.Append(tool.Name).Append('\n').Append(tool.Strict ? "strict\n" : "\n").Append(tool.Description).Append('\n')
                .Append(tool.WireSchema.GetRawText()).Append('\n');
        }

        text.Append(data.FinalResponseWireSchema.GetRawText()).Append('\n');
        foreach (var segment in SystemSegments(data))
        {
            text.Append(segment).Append('\n');
        }

        return text.ToString();
    }

    /// <param name="data">Prompts and texts of the run.</param>
    /// <param name="tools">Tools of the run.</param>
    /// <param name="context">Memory of the thread.</param>
    /// <param name="runContext">From <see cref="RunContextText"/>.</param>
    /// <param name="question">The question.</param>
    public static Prompt Build(
        AgentData data, IReadOnlyList<ToolDefinition> tools, ConversationContext context, string runContext, string question)
    {
        var segments = SystemSegments(data).Select(text => (AIContent)new TextContent(text)).ToList();
        LlmCall.MarkCached(segments[^1]);
        var messages = new List<ChatMessage> { new(ChatRole.System, segments) };

        if (!string.IsNullOrWhiteSpace(context.SummaryText))
        {
            messages.Add(new(ChatRole.User, $"<conversation_summary>\n{Plain(context.SummaryText)}\n</conversation_summary>"));
        }

        // The store has already chosen them: no more than Memory:HistoryTurns, and only what fits into the budget.
        var historyAt = messages.Count;
        foreach (var turn in context.Turns)
        {
            messages.Add(new(ChatRole.User, Plain(turn.UserText)));
            messages.Add(new(ChatRole.Assistant, Plain(AnswerOf(turn))));
        }

        if (messages.Count > 1)
        {
            LlmCall.MarkCached(messages[^1].Contents[^1]);
        }

        messages.Add(new(ChatRole.User, [new TextContent(runContext), new TextContent($"<question>\n{Plain(question)}\n</question>")]));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(PrefixText(data, tools))));
        return new(messages, [.. tools.Select(tool => new ToolDeclaration(tool))], hash, historyAt, context.Turns.Count * 2);
    }

    /// <summary>
    /// What the model has to know about this run and user. The row scope is there as a description only: the queries get it
    /// from code (FR-SEC-013).
    /// </summary>
    /// <param name="disabledEntries">
    /// Entries the tenant has switched off (E06 §3.5). They stay in the shared prefix, so that it is the same for every tenant, and
    /// are named here, behind the cache breakpoint (FR-AGT-003).
    /// </param>
    public static string RunContextText(
        AgentData data,
        TenantUserContext caller,
        HierarchyScope? scope,
        DateOnly today,
        ReplyLanguage language,
        LastQuerySpec? lastQuery,
        bool canReadData,
        IReadOnlyList<string>? disabledEntries = null)
    {
        var last = lastQuery is null
            ? "none"
            // Filter values can come from the tenant database, so the query is marked like a tool result.
            : $"{ToolResultText.Begin} id=\"last_query\">>>\n{Escape(QuerySpecJson.Write(lastQuery.Spec))}\n{ToolResultText.End}";
        var text = TextTemplates.FillText(
            data.RunContextTemplate,
            ("today", today.ToString("yyyy-MM-dd (dddd)", CultureInfo.InvariantCulture)),
            ("financial_year", IndiaTime.FinancialYearName(today)),
            ("role", caller.Role),
            ("language", ReplyLanguages.TagOf(language)),
            ("data_access", canReadData ? "available" : "not connected yet"),
            ("tier3", canReadData && ToolRegistry.MayUseTier3(caller) ? "on" : "off"),
            ("scope", scope switch
            {
                null => "not resolved",
                { AllMappedDealers: true } => $"{scope.Node}, which has every dealer of the distributor",
                _ => scope.Node,
            }),
            ("sales_default", SalesDefaultOf(caller.Role)),
            ("last_query", last));
        if (disabledEntries is not { Count: > 0 })
        {
            return text;
        }

        // Ids of our own catalogue only: no text of a user or of the tenant database.
        const string End = "</run_context>";
        var line = $"catalogue_entries_switched_off_for_this_tenant: {string.Join(", ", disabledEntries)} (they do not exist for this user; do not offer them)\n";
        var at = text.LastIndexOf(End, StringComparison.Ordinal);
        return at < 0 ? text + "\n" + line.TrimEnd() : text[..at] + line + text[at..];
    }

    /// <summary>The KPI that "sales" means for a role when the user names none (BR-AGT-E05-19).</summary>
    public static string SalesDefaultOf(string role) => role switch
    {
        "MDD" or "SMD" => "tertiary and activation, side by side",
        "DEALER" => "own activation and own tertiary",
        _ => "activation",
    };

    private static IEnumerable<string> SystemSegments(AgentData data)
    {
        yield return data.SystemPrompt;
        yield return $"<business_definitions>\n{data.Definitions}\n</business_definitions>";
        if (data.CatalogueIndex.Length > 0)
        {
            yield return $"<catalogue_index>\n{data.CatalogueIndex}\n</catalogue_index>";
        }
    }

    private static string AnswerOf(ConversationTurn turn)
    {
        var text = turn.AssistantText.Length > 0 ? turn.AssistantText : "(only figures were shown)";
        return turn.InterpretationText is { } line ? $"{text}\n[{line}]" : text;
    }

    /// <summary>
    /// Text of a user or of an earlier answer cannot open or close one of our sections. The visible text stays the same.
    /// </summary>
    internal static string Plain(string text)
    {
        foreach (var mark in (ReadOnlySpan<string>)["run_context", "question", "conversation_summary", "business_definitions", "catalogue_index", "new_turns"])
        {
            text = text.Replace($"<{mark}", $"‹{mark}", StringComparison.OrdinalIgnoreCase).Replace($"</{mark}", $"‹/{mark}", StringComparison.OrdinalIgnoreCase);
        }

        return text.Replace("<<<", "‹‹‹", StringComparison.Ordinal);
    }

    private static string Escape(string json) =>
        json.Replace("<", "\\u003C", StringComparison.Ordinal).Replace(">", "\\u003E", StringComparison.Ordinal);
}
