using Colorfly.Agent.Core.Conversations;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Conversations;

/// <inheritdoc cref="ITokenEstimator"/>
internal sealed class TokenEstimator(IOptions<MemoryOptions> options) : ITokenEstimator
{
    private const char LastLatin = 'ɏ';

    public int Estimate(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        // Every other script counts like Devanagari, which needs more tokens than Latin.
        var latin = text.Count(c => c <= LastLatin);
        return (int)Math.Ceiling(
            (latin / options.Value.CharsPerTokenLatin) + ((text.Length - latin) / options.Value.CharsPerTokenDevanagari));
    }
}
