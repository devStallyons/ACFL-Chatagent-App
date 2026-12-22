using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>Hashes tenant secrets: <c>v&lt;pepper version&gt;$</c> and base64url(HMAC-SHA256(pepper, secret)) (BR-TEN-E02-09).</summary>
internal sealed class SecretHasher
{
    private const int MinPepperBytes = 32;

    private readonly Dictionary<int, byte[]> peppers = [];

    public SecretHasher(IOptions<SecretPepperOptions> options)
    {
        CurrentVersion = options.Value.CurrentPepperVersion;
        foreach (var (version, value) in options.Value.SecretPeppers)
        {
            // The messages name the setting and never the value.
            var setting = $"{SecretPepperOptions.Section}:SecretPeppers:{version}";
            if (!int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
            {
                Problem ??= $"{setting}: the version must be a whole number from 1.";
            }
            else if (Decode(value) is { Length: >= MinPepperBytes } pepper)
            {
                peppers[number] = pepper;
            }
            else
            {
                Problem ??= $"{setting} must be at least {MinPepperBytes} bytes in base64.";
            }
        }

        if (!peppers.ContainsKey(CurrentVersion))
        {
            Problem ??= string.Create(CultureInfo.InvariantCulture, $"{SecretPepperOptions.Section}:SecretPeppers:{CurrentVersion} is not set.");
        }
    }

    /// <summary>What is wrong with the settings; null when secrets can be hashed.</summary>
    public string? Problem { get; }

    public int CurrentVersion { get; }

    public bool TryGetPepper(int version, [NotNullWhen(true)] out byte[]? pepper) => peppers.TryGetValue(version, out pepper);

    public string Hash(SensitiveText secret)
    {
        if (Problem is not null || !TryGetPepper(CurrentVersion, out var pepper))
        {
            throw new RegistryException(RegistryProblem.Refused, Problem ?? "No pepper.");
        }

        var hmac = HMACSHA256.HashData(pepper, Encoding.UTF8.GetBytes(secret.Reveal()));
        return string.Create(CultureInfo.InvariantCulture, $"v{CurrentVersion}${Base64Url.EncodeToString(hmac)}");
    }

    /// <summary>Splits a stored hash; null when there is none or it is not valid, so that no secret can match it.</summary>
    public static TenantSecretHash? Parse(string? stored)
    {
        if (stored?.Split('$') is not [['v', .. var version], var encoded]
            || !int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }

        var hmac = new byte[HMACSHA256.HashSizeInBytes];
        return Base64Url.IsValid(encoded, out var length) && length == hmac.Length
            && Base64Url.TryDecodeFromChars(encoded, hmac, out var written) && written == hmac.Length
            ? new(number, hmac)
            : null;
    }

    private static byte[]? Decode(string? value)
    {
        try
        {
            return Convert.FromBase64String(value ?? string.Empty);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
