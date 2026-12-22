using System.Text;
using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.AgentLoop;

/// <summary>Rules of <c>prompts/output-guard.yaml</c>.</summary>
/// <param name="Patterns">Connection strings, keys and the like.</param>
/// <param name="InternalHosts">Names of our own machines.</param>
public sealed record GuardRules(IReadOnlyList<GuardPattern> Patterns, IReadOnlyList<string> InternalHosts);

/// <param name="Id">For the audit trail.</param>
/// <param name="Expression">What must not be in a text.</param>
public sealed record GuardPattern(string Id, Regex Expression);

/// <summary>Names that must never appear in an answer. Implemented with the tenant registry.</summary>
public interface IProtectedNames
{
    /// <summary>Display names of all tenants but this one.</summary>
    IReadOnlyList<string> OtherTenants(Guid tenantId);

    /// <summary>Hosts and addresses of the tenant databases and of the agent's own database.</summary>
    IReadOnlyList<string> Hosts { get; }
}

/// <param name="EventType">Type of the audit event.</param>
/// <param name="RuleId">What was found; never the text itself.</param>
public sealed record GuardHit(string EventType, string RuleId);

/// <summary>Checks every text of the model before a user or the memory gets it (FR-AGT-009, BR-AGT-E05-13).</summary>
public sealed partial class OutputGuard(IProtectedNames names)
{
    public const string CanaryLeak = "security.canary_leak";
    public const string SecretPattern = "security.secret_pattern";
    public const string CrossTenantName = "security.cross_tenant_name";

    /// <summary>Shorter names are ordinary words too often.</summary>
    private const int MinNameLength = 4;

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>The first rule that the texts break, or null when they may be shown.</summary>
    public GuardHit? Find(IEnumerable<string> texts, AgentData data, TenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(texts);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(tenant);

        // Also together: a secret can be spread over a question and its options.
        var parts = texts.Where(text => !string.IsNullOrEmpty(text)).Select(Normalize).ToList();
        var joined = string.Join(' ', parts);
        var compact = Separators().Replace(string.Concat(parts), "");
        if (compact.Contains(Separators().Replace(data.Canary, ""), StringComparison.OrdinalIgnoreCase))
        {
            return new(CanaryLeak, "canary");
        }

        try
        {
            if (data.Guard.Patterns.FirstOrDefault(pattern => pattern.Expression.IsMatch(joined)) is { } broken)
            {
                return new(SecretPattern, broken.Id);
            }

            if (names.Hosts.Concat(data.Guard.InternalHosts).Any(host => ContainsWord(joined, host)))
            {
                return new(SecretPattern, "infrastructure");
            }

            // The name of the own tenant may contain the name of another one.
            var withoutOwn = joined.Replace(Normalize(tenant.DisplayName), " ", StringComparison.OrdinalIgnoreCase);
            return names.OtherTenants(tenant.TenantId).Any(name => ContainsWord(withoutOwn, name)) ? new(CrossTenantName, "tenant_name") : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return new(SecretPattern, "timeout"); // not checked is not safe
        }
    }

    /// <summary>Takes SQL out of a text for a role that may not see it.</summary>
    public static string RemoveSql(string text, TenantUserContext caller) =>
        Tools.ToolRegistry.MayUseTier3(caller) ? text : Sql().Replace(text, "").Trim();

    private static bool ContainsWord(string text, string name)
    {
        var word = Normalize(name).Trim();
        return word.Length >= MinNameLength
            && Regex.IsMatch(
                text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(word)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
    }

    /// <summary>One form for letters that look the same, and no invisible characters.</summary>
    private static string Normalize(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var rune in text.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) != System.Globalization.UnicodeCategory.Format)
            {
                result.Append(rune.ToString());
            }
        }

        return result.ToString();
    }

    [GeneratedRegex(@"[\s\p{P}]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex Separators();

    // From SELECT to the end of the paragraph or code block.
    [GeneratedRegex(@"(?:```[a-z]*\s*)?\bSELECT\b(?:(?!\n\s*\n|```)[\s\S])+?\bFROM\b(?:(?!\n\s*\n|```)[\s\S])*(?:```)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex Sql();
}
