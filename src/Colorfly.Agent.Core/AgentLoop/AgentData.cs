using System.Text.Json;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Tools;

namespace Colorfly.Agent.Core.AgentLoop;

/// <summary>
/// The prompts, texts, guard rules and tool schemas of the data files (FR-AGT-006). Immutable: a run keeps the one it
/// started with.
/// </summary>
public sealed record AgentData
{
    /// <summary>Segment S1: the same for every tenant, with the canary of this prompt version in it.</summary>
    public required string SystemPrompt { get; init; }

    /// <summary>Segment S2: what the business words mean.</summary>
    public required string Definitions { get; init; }

    /// <summary>Segment S3: one line per report and metric. Empty until E06.</summary>
    public string CatalogueIndex { get; init; } = "";

    public required string RunContextTemplate { get; init; }

    public required string SummaryPrompt { get; init; }

    /// <summary>At most 32 characters.</summary>
    public required string SummaryPromptVersion { get; init; }

    /// <summary>Version in the header of the system prompt, and a hash over all prompt files.</summary>
    public required string PromptVersion { get; init; }

    public required string ToolManifestVersion { get; init; }

    public required string CatalogueVersion { get; init; }

    /// <summary>The catalogue that <see cref="CatalogueIndex"/> and <see cref="CatalogueVersion"/> come from; null without one.</summary>
    public Catalogues.ICatalogueSnapshot? Catalogue { get; init; }

    /// <summary>Random text in the system prompt. An answer that contains it has leaked the prompt.</summary>
    public required string Canary { get; init; }

    public required GuardRules Guard { get; init; }

    public required IReadOnlySet<string> HinglishWords { get; init; }

    /// <summary>All tools of the manifest, in its order.</summary>
    public required IReadOnlyList<ToolDefinition> Tools { get; init; }

    /// <summary>Schema of the final answer (E05 §5.1.13).</summary>
    public required JsonElement FinalResponseSchema { get; init; }

    /// <summary>The same for the API.</summary>
    public required JsonElement FinalResponseWireSchema { get; init; }

    public required LanguageTexts English { get; init; }

    public required LanguageTexts Hindi { get; init; }

    /// <summary>Own notices; the refusals and the interpretation line are English until there are own ones.</summary>
    public required LanguageTexts Hinglish { get; init; }

    public LanguageTexts TextsOf(ReplyLanguage language) => language switch
    {
        ReplyLanguage.Hindi => Hindi,
        ReplyLanguage.Hinglish => Hinglish,
        _ => English,
    };
}

/// <param name="Refusals">Fixed answers when there is no text of the model.</param>
/// <param name="Notices">Remarks about an answer.</param>
/// <param name="Interpretation">Parts of the interpretation line.</param>
public sealed record LanguageTexts(TextTemplates Refusals, TextTemplates Notices, TextTemplates Interpretation);

/// <summary>Gives the data files as they are now.</summary>
public interface IAgentDataSource
{
    /// <exception cref="InvalidOperationException">The files are missing or wrong. The message names the file.</exception>
    AgentData Current { get; }
}
