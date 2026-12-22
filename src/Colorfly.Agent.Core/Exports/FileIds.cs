using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Colorfly.Agent.Core.Exports;

/// <summary>
/// Id of a file: <c>fl_</c> and 128 random bits in 26 characters of Crockford base32, the first of them 0-7. It says
/// nothing about its owner, and a signed link carries it in 16 bytes (BR-EXP-E09-32).
/// </summary>
public static partial class FileIds
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int Characters = 26;

    public static string New()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return FromBytes(bytes);
    }

    public static bool IsValid(ReadOnlySpan<char> value) => Pattern().IsMatch(value);

    /// <summary>The 16 bytes of an id, most significant first.</summary>
    /// <returns>False for an id that is not valid, or one of before the 16-byte form whose first character is above 7.</returns>
    public static bool TryToBytes(string id, Span<byte> bytes)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (!IsValid(id) || bytes.Length < 16)
        {
            return false;
        }

        UInt128 value = 0;
        foreach (var character in id.AsSpan(3))
        {
            if (value >> 123 != 0)
            {
                return false; // more than 128 bits
            }

            value = (value << 5) | (uint)Alphabet.IndexOf(character, StringComparison.Ordinal);
        }

        BinaryPrimitives.WriteUInt128BigEndian(bytes, value);
        return true;
    }

    /// <summary>The id of 16 bytes, most significant first.</summary>
    public static string FromBytes(ReadOnlySpan<byte> bytes)
    {
        var value = BinaryPrimitives.ReadUInt128BigEndian(bytes);
        return "fl_" + string.Create(Characters, value, static (chars, rest) =>
        {
            for (var i = chars.Length - 1; i >= 0; i--)
            {
                chars[i] = Alphabet[(int)(rest & 31)];
                rest >>= 5;
            }
        });
    }

    [GeneratedRegex(@"^fl_[0-9A-HJKMNP-TV-Z]{26}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
