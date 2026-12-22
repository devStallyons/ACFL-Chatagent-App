using System.Collections.Frozen;

namespace Colorfly.Agent.Core.Answers;

/// <summary>Fixed texts of one language from a data file. Placeholders are names in braces.</summary>
public sealed class TextTemplates(string source, IReadOnlyDictionary<string, string> texts)
{
    private readonly FrozenDictionary<string, string> texts = texts.ToFrozenDictionary(StringComparer.Ordinal);

    /// <exception cref="InvalidOperationException">The file does not have the text.</exception>
    public string Get(string key) =>
        texts.TryGetValue(key, out var text) ? text : throw new InvalidOperationException($"{source} has no text {key}.");

    public bool Has(string key) => texts.ContainsKey(key);

    /// <summary>Puts in the values. Braces inside a value stay as they are.</summary>
    public string Fill(string key, params ReadOnlySpan<(string Name, string Value)> values) => Replace(Get(key), values);

    /// <summary>The same for a template that is a file of its own.</summary>
    public static string FillText(string template, params ReadOnlySpan<(string Name, string Value)> values) => Replace(template, values);

    private static string Replace(string template, ReadOnlySpan<(string Name, string Value)> values)
    {
        ArgumentNullException.ThrowIfNull(template);
        var result = new System.Text.StringBuilder(template.Length + 64);
        for (var i = 0; i < template.Length; i++)
        {
            var end = template[i] == '{' ? template.IndexOf('}', i) : -1;
            var name = end < 0 ? default : template.AsSpan(i + 1, end - i - 1);
            var found = false;
            foreach (var (key, value) in values)
            {
                if (end > 0 && name.SequenceEqual(key))
                {
                    result.Append(value);
                    i = end;
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                result.Append(template[i]);
            }
        }

        return result.ToString();
    }
}
