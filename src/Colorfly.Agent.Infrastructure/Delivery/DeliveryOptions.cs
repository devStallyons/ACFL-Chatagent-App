using System.Globalization;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Delivery;

/// <summary>
/// Section <c>Colorfly:Delivery</c> (E10 §7). Under <c>Colorfly:</c> like every setting that may come from a secret file.
/// </summary>
public sealed class DeliveryOptions
{
    public const string Section = "Colorfly:Delivery";

    /// <summary>Phase flag: false in the PoC. Off, the tool <c>propose_delivery</c> is not offered [DR-0187].</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>R1 (FR-DLV-015): contact ids approved by an admin. Must stay false in the MVP.</summary>
    public bool AllowApprovedContacts { get; set; }

    /// <summary>How long a card can be approved, 5-60 minutes.</summary>
    public int ConfirmationTtlMinutes { get; set; } = 15;

    public RetryOptions Retry { get; set; } = new();

    /// <summary>Deliveries per user and IST day, 1-200 [DR-0133].</summary>
    public int MaxPerUserPerDay { get; set; } = 20;

    /// <summary>Deliveries per tenant and IST day, 10-5,000 [DR-0133].</summary>
    public int MaxPerTenantPerDay { get; set; } = 500;

    public QueueOptions Queue { get; set; } = new();

    /// <summary>Address of the public listener as mail recipients and Meta reach it, for the links <c>/f/</c> and <c>/u/</c>.</summary>
    public string PublicBaseUrl { get; set; } = "http://localhost:8080";

    /// <summary>Days a WhatsApp media id is used again; Meta keeps media 30 days.</summary>
    public int MediaReuseDays { get; set; } = 29;

    public sealed class RetryOptions
    {
        /// <summary>Waits before the 2nd, 3rd and 4th attempt. Null: 1, 5 and 15 minutes.</summary>
        public int[]? DelaysMinutes { get; set; }

        public IReadOnlyList<int> Delays => DelaysMinutes is { Length: > 0 } delays ? delays : [1, 5, 15];
    }

    public sealed class QueueOptions
    {
        /// <summary>Workers of the Hangfire queue <c>deliveries</c>, 1-16.</summary>
        public int Workers { get; set; } = 4;

        /// <summary>False: this instance only enqueues, another one sends.</summary>
        public bool RunServer { get; set; } = true;
    }
}

/// <summary>Section <c>Colorfly:Email</c>.</summary>
public sealed class EmailOptions
{
    public const string Section = "Colorfly:Email";

    /// <summary><c>Smtp</c> or <c>Ses</c>. Null: <see cref="Mode"/>, which compose sets.</summary>
    public string? Provider { get; set; }

    /// <summary>Older name of <see cref="Provider"/>.</summary>
    public string? Mode { get; set; }

    public string ProviderName => Provider ?? Mode ?? "Smtp";

    /// <summary>Sender on the verified sending domain. The reserved domain <c>.example</c> is for development only.</summary>
    public string From { get; set; } = "reports@reports.colorfly.example";

    public string FromName { get; set; } = "Colorfly Reports";

    /// <summary>Largest file sent as an attachment; larger files go as a link (DR-0037).</summary>
    public long AttachMaxBytes { get; set; } = 5_242_880;

    public SmtpOptions Smtp { get; set; } = new();

    public SesOptions Ses { get; set; } = new();

    public string FromDomain => From[(From.LastIndexOf('@') + 1)..];

    public sealed class SmtpOptions
    {
        public string Host { get; set; } = "mailpit";

        public int Port { get; set; } = 1025;

        /// <summary><c>None</c> (Mailpit), <c>StartTls</c>, <c>SslOnConnect</c> or <c>Auto</c>.</summary>
        public string Security { get; set; } = "None";

        public string? User { get; set; }

        public string? Password { get; set; }

        public int TimeoutSeconds { get; set; } = 30;
    }

    public sealed class SesOptions
    {
        public string Region { get; set; } = "ap-south-1";

        public string ConfigurationSet { get; set; } = "colorfly-reports";

        /// <summary>For tests only: another endpoint than AWS.</summary>
        public string? ServiceUrl { get; set; }
    }
}

/// <summary>Section <c>Colorfly:WhatsApp</c>.</summary>
public sealed class WhatsAppOptions
{
    public const string Section = "Colorfly:WhatsApp";

    /// <summary><c>Stub</c> writes sends to the log; <c>Live</c> calls the Cloud API.</summary>
    public string Mode { get; set; } = "Stub";

    public bool IsLive => string.Equals(Mode, "Live", StringComparison.OrdinalIgnoreCase);

    public string GraphBaseUrl { get; set; } = "https://graph.facebook.com";

    /// <summary>Checked each quarter [ASSUMPTION].</summary>
    public string GraphApiVersion { get; set; } = "v23.0";

    public string? PhoneNumberId { get; set; }

    public string? WabaId { get; set; }

    public string? AccessToken { get; set; }

    /// <summary>Key of <c>X-Hub-Signature-256</c>. Without it every webhook POST is refused.</summary>
    public string? AppSecret { get; set; }

    /// <summary>Answer of the GET verification. Without it every verification is refused.</summary>
    public string? VerifyToken { get; set; }

    /// <summary>Unique numbers per rolling 24 h outside a window, by the tier of Meta (BR-DLV-E10-25).</summary>
    public int DailyUniqueLimit { get; set; } = 250;

    public int SendTimeoutSeconds { get; set; } = 10;

    public int UploadTimeoutSeconds { get; set; } = 60;
}

/// <summary>Section <c>Colorfly:Unsubscribe</c> and the link keys of files.</summary>
public sealed class DeliveryKeyOptions
{
    public const string Section = "Colorfly:Unsubscribe";

    /// <summary>
    /// Key id to base64 key of at least 32 bytes; the highest id signs. Empty: a key derived from the secret pepper.
    /// </summary>
    public Dictionary<string, string> LinkKeys { get; } = [];
}

internal sealed class DeliveryOptionsValidator : IValidateOptions<DeliveryOptions>, IValidateOptions<EmailOptions>, IValidateOptions<WhatsAppOptions>
{
    public ValidateOptionsResult Validate(string? name, DeliveryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var problems = new List<string>();
        Range(problems, $"{DeliveryOptions.Section}:ConfirmationTtlMinutes", options.ConfirmationTtlMinutes, 5, 60);
        Range(problems, $"{DeliveryOptions.Section}:MaxPerUserPerDay", options.MaxPerUserPerDay, 1, 200);
        Range(problems, $"{DeliveryOptions.Section}:MaxPerTenantPerDay", options.MaxPerTenantPerDay, 10, 5_000);
        Range(problems, $"{DeliveryOptions.Section}:Queue:Workers", options.Queue.Workers, 1, 16);
        Range(problems, $"{DeliveryOptions.Section}:MediaReuseDays", options.MediaReuseDays, 1, 29);
        if (options.Retry.Delays.Count != 3 || options.Retry.Delays.Any(delay => delay is < 1 or > 1_440))
        {
            problems.Add($"{DeliveryOptions.Section}:Retry:DelaysMinutes must be 3 values of 1-1440.");
        }

        if (options.AllowApprovedContacts)
        {
            problems.Add($"{DeliveryOptions.Section}:AllowApprovedContacts is a setting of R1 and must be false.");
        }

        if (!Uri.TryCreate(options.PublicBaseUrl, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            problems.Add($"{DeliveryOptions.Section}:PublicBaseUrl must be an absolute http or https address.");
        }

        return Result(problems);
    }

    public ValidateOptionsResult Validate(string? name, EmailOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var problems = new List<string>();
        if (options.ProviderName is not ("Smtp" or "Ses"))
        {
            problems.Add($"{EmailOptions.Section}:Provider must be Smtp or Ses.");
        }

        if (Core.Delivery.Addresses.NormalizeEmail(options.From) is null)
        {
            problems.Add($"{EmailOptions.Section}:From must be one email address.");
        }

        if (options.AttachMaxBytes is < 1 or > 10_485_760)
        {
            problems.Add($"{EmailOptions.Section}:AttachMaxBytes must be 1 to 10,485,760.");
        }

        if (options.Smtp.Security is not ("None" or "StartTls" or "SslOnConnect" or "Auto"))
        {
            problems.Add($"{EmailOptions.Section}:Smtp:Security must be None, StartTls, SslOnConnect or Auto.");
        }

        Range(problems, $"{EmailOptions.Section}:Smtp:Port", options.Smtp.Port, 1, 65_535);
        return Result(problems);
    }

    public ValidateOptionsResult Validate(string? name, WhatsAppOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var problems = new List<string>();
        if (!options.IsLive && !string.Equals(options.Mode, "Stub", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"{WhatsAppOptions.Section}:Mode must be Stub or Live.");
        }

        if (options.IsLive)
        {
            foreach (var (setting, value) in new[]
            {
                ("PhoneNumberId", options.PhoneNumberId), ("WabaId", options.WabaId), ("AccessToken", options.AccessToken),
                ("AppSecret", options.AppSecret), ("VerifyToken", options.VerifyToken),
            })
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    problems.Add($"{WhatsAppOptions.Section}:{setting} is required in Live mode.");
                }
            }
        }

        Range(problems, $"{WhatsAppOptions.Section}:DailyUniqueLimit", options.DailyUniqueLimit, 1, 1_000_000);
        return Result(problems);
    }

    private static void Range(List<string> problems, string setting, int value, int min, int max)
    {
        if (value < min || value > max)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"{setting} must be {min} to {max}."));
        }
    }

    private static ValidateOptionsResult Result(List<string> problems) => problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
}
