using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Admin;

/// <summary>Section <c>Admin</c> (E14 §7.1).</summary>
public sealed class AdminOptions
{
    public const string Section = "Admin";

    /// <summary>The pepper setting, for messages: they name it and never its value.</summary>
    public const string PepperSetting = Section + ":KeyPepper";

    /// <summary>
    /// Addresses or networks (CIDR) that may call <c>/admin/v1</c>. Empty, the default, denies every request: each
    /// environment must set its own private network.
    /// </summary>
    public IList<string> AllowedCidrs { get; init; } = [];

    /// <summary>Failed authentications per IP and minute; the last of them blocks the IP.</summary>
    public int FailedAuthPerMinute { get; set; } = 5;

    /// <summary>How long a blocked IP gets 429.</summary>
    public int BlockMinutes { get; set; } = 15;

    /// <summary>Key of the HMAC of the admin key secrets, base64, at least 32 bytes. From the secret store only.</summary>
    public string? KeyPepper { get; set; }

    /// <summary>The pepper as bytes; null when it is missing or too short.</summary>
    internal byte[]? PepperBytes()
    {
        if (string.IsNullOrWhiteSpace(KeyPepper))
        {
            return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(KeyPepper);
            return bytes.Length >= 32 ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Null when the text is neither a network nor a single address.</summary>
    public static IPNetwork? ParseNetwork(string? text)
    {
        if (IPNetwork.TryParse(text, out var network))
        {
            return network;
        }

        if (!IPAddress.TryParse(text, out var address))
        {
            return null;
        }

        address = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return new IPNetwork(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
    }
}

/// <summary>Ranges of E14 §7.1. The errors name the setting, never a value.</summary>
/// <param name="pepperRequired">Outside Development the pepper must be set, or no admin key could ever work.</param>
public sealed class AdminOptionsValidator(bool pepperRequired) : IValidateOptions<AdminOptions>
{
    public ValidateOptionsResult Validate(string? name, AdminOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        for (var i = 0; i < options.AllowedCidrs.Count; i++)
        {
            if (AdminOptions.ParseNetwork(options.AllowedCidrs[i]) is null)
            {
                errors.Add($"{AdminOptions.Section}:AllowedCidrs:{i} is not an address or a network in CIDR notation.");
            }
        }

        if (options.FailedAuthPerMinute is < 1 or > 100)
        {
            errors.Add($"{AdminOptions.Section}:FailedAuthPerMinute must be from 1 to 100.");
        }

        if (options.BlockMinutes is < 1 or > 1440)
        {
            errors.Add($"{AdminOptions.Section}:BlockMinutes must be from 1 to 1440.");
        }

        if (options.PepperBytes() is null && (pepperRequired || !string.IsNullOrWhiteSpace(options.KeyPepper)))
        {
            errors.Add($"{AdminOptions.PepperSetting} must be at least 32 bytes in base64; it may only be missing in Development.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
