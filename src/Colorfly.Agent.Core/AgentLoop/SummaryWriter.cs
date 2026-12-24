using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Llm;
using Microsoft.Extensions.AI;

namespace Colorfly.Agent.Core.AgentLoop;

/// <summary>Writes the rolling summary of a thread with the model (E04 §3.3).</summary>
/// <param name="models">The model of the moment; null: <see cref="LlmOptions.ModelInUse"/>.</param>
public sealed class SummaryWriter(
    IChatClient model, IAgentDataSource files, OutputGuard guard, IAuditLog audit, LlmOptions options, ModelSwitch? models = null) : ISummaryWriter
{
    /// <summary>
    /// The estimate counts about two tokens per English word, and the model writes up to a fifth more words than it is asked
    /// for (Hindi long-chat run 2026-12-18: 705 for 600). The rest is room for names.
    /// </summary>
    private const double WordsPerToken = 0.3;

    private const string OpenTag = "<conversation_summary>";
    private const string CloseTag = "</conversation_summary>";

    public async Task<SummaryDraft> WriteAsync(SummaryRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var data = files.Current;
        var words = (int)(request.MaxTokens * WordsPerToken);
        var system = TextTemplates.FillText(data.SummaryPrompt, ("max_words", words.ToString(CultureInfo.InvariantCulture)));
        var call = new LlmCall(
            request.Run, LlmPurpose.Summary, Seq: 0, options.Effort.Summary, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(system))))
        {
            Model = models?.Current,
        };
        var chat = new ChatOptions { MaxOutputTokens = options.MaxTokens };
        call.AttachTo(chat);

        var reply = await model.GetResponseAsync([new(ChatRole.System, system), new(ChatRole.User, InputOf(request))], chat, ct);
        if (reply.FinishReason != ChatFinishReason.Stop)
        {
            throw new InvalidOperationException("The model did not finish the summary.");
        }

        var text = WithoutTags(string.Concat(reply.Messages.SelectMany(message => message.Contents).OfType<TextContent>().Select(content => content.Text)));
        if (guard.Find([text], data, request.Run.Caller.Tenant) is { } hit)
        {
            await audit.WriteEventAsync(
                new AuditEvent(hit.EventType, "system", AuditOutcome.Failed)
                {
                    TenantId = request.Run.Caller.TenantId,
                    RunId = request.Run.RunId.Value,
                    Payload = new Dictionary<string, object?> { ["rule"] = hit.RuleId, ["purpose"] = "summary" },
                },
                ct);
            throw new InvalidOperationException("The output guard blocked the summary.");
        }

        return new(text, data.SummaryPromptVersion, call.Usage?.TotalInput ?? 0, call.Usage?.Output ?? 0);
    }

    /// <summary>The model can wrap its summary in the tags of its input; they would be stored and sent again.</summary>
    private static string WithoutTags(string text)
    {
        text = text.Trim();
        if (text.StartsWith(OpenTag, StringComparison.OrdinalIgnoreCase))
        {
            text = text[OpenTag.Length..];
        }

        if (text.EndsWith(CloseTag, StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^CloseTag.Length];
        }

        return text.Trim();
    }

    private static string InputOf(SummaryRequest request)
    {
        var text = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(request.PreviousSummary))
        {
            text.Append(OpenTag).Append('\n').Append(PromptAssembler.Plain(request.PreviousSummary)).Append('\n').Append(CloseTag).Append('\n');
        }

        text.Append("<new_turns>\n");
        foreach (var turn in request.Turns)
        {
            text.Append("User: ").Append(PromptAssembler.Plain(turn.UserText)).Append('\n')
                .Append("Assistant: ").Append(PromptAssembler.Plain(turn.AssistantText)).Append('\n');
            if (turn.InterpretationText is { } line)
            {
                text.Append('[').Append(PromptAssembler.Plain(line)).Append("]\n");
            }
        }

        return text.Append("</new_turns>").ToString();
    }
}
