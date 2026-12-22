using System.Security.Cryptography;

namespace Colorfly.Agent.Core.Text;

/// <summary>Crockford base32: 5 bits per character, without the letters I, L, O and U.</summary>
internal static class Crockford32
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary><paramref name="length"/> characters of 5 random bits each, from a cryptographic generator.</summary>
    public static string Random(int length) => RandomNumberGenerator.GetString(Alphabet, length);

    /// <summary>The lowest 5 × <paramref name="length"/> bits of <paramref name="value"/>, most significant character first.</summary>
    public static string Encode(long value, int length) => string.Create(length, value, static (chars, rest) =>
    {
        for (var i = chars.Length - 1; i >= 0; i--)
        {
            chars[i] = Alphabet[(int)(rest & 31)];
            rest >>= 5;
        }
    });
}
