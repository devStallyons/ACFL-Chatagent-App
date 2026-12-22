using System.Runtime.CompilerServices;
using Colorfly.Agent.Core.Text;

namespace Colorfly.Agent.Core.Answers;

/// <summary>Cuts a checked text into pieces for the event stream (BR-AGT-E05-13).</summary>
public static class TextChunks
{
    private const int MaxLength = 200;

    public static async IAsyncEnumerable<string> Of(string text, [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        await Task.CompletedTask;
        for (var start = 0; start < text.Length;)
        {
            ct.ThrowIfCancellationRequested();
            var length = SafeText.LengthWithin(text, start, MaxLength);
            if (start + length < text.Length)
            {
                // Better behind a space than in a word.
                var space = text.LastIndexOf(' ', start + length - 1, length);
                length = space > start ? space - start + 1 : length;
            }

            yield return text.Substring(start, length);
            start += length;
        }
    }
}
