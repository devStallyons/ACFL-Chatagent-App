using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>Section <c>Colorfly:Registry</c> (E02 §7.1).</summary>
public sealed class RegistryOptions
{
    public const string Section = "Colorfly:Registry";

    public string Path { get; set; } = "/var/lib/colorfly/registry/tenants.db";

    /// <summary>How often the API looks for a new generation.</summary>
    public int PollSeconds { get; set; } = 5;

    /// <summary>How often the API reads all tenants again, also without a new generation.</summary>
    public int FullReloadSeconds { get; set; } = 60;

    /// <summary>Age of the snapshot from which the instance is no longer Ready.</summary>
    public int StaleAfterSeconds { get; set; } = 120;

    /// <summary>Where <c>registry backup</c> writes when no destination is given (FR-TEN-017).</summary>
    public string BackupFolder { get; set; } = "/backups/registry";
}

/// <summary>Section <c>Colorfly:Security</c>: the keys of the secret hashes (BR-TEN-E02-09).</summary>
public sealed class SecretPepperOptions
{
    public const string Section = "Colorfly:Security";

    /// <summary>Version to key, base64, at least 32 bytes. Keep old versions as long as a stored hash uses them.</summary>
    public Dictionary<string, string> SecretPeppers { get; } = [];

    /// <summary>Version that new hashes use.</summary>
    public int CurrentPepperVersion { get; set; } = 1;
}

/// <summary>Section <c>Colorfly:Tenancy</c>.</summary>
public sealed class TenancyOptions
{
    public const string Section = "Colorfly:Tenancy";

    /// <summary>How long the old secret stays valid after a rotation, unless the operator says otherwise.</summary>
    public int DefaultGraceDays { get; set; } = 7;
}

/// <summary>Section <c>Colorfly:TenantDb</c>.</summary>
public sealed class TenantDbOptions
{
    public const string Section = "Colorfly:TenantDb";

    public int ConnectTimeoutSeconds { get; set; } = 10;

    /// <summary>Connections per tenant and instance.</summary>
    public int MaxPoolSize { get; set; } = 5;

    public BreakerOptions Breaker { get; set; } = new();

    /// <summary>Limit for a whole connection test.</summary>
    public int TestBudgetSeconds { get; set; } = 15;
}

public sealed class BreakerOptions
{
    /// <summary>Consecutive connection failures that open the breaker.</summary>
    public int FailureThreshold { get; set; } = 3;

    /// <summary>How long the breaker stays open before one trial is allowed.</summary>
    public int OpenSeconds { get; set; } = 60;
}

/// <summary>Ranges of E02 §7.1. The errors name the setting.</summary>
internal sealed class TenancyOptionsValidator
    : IValidateOptions<RegistryOptions>, IValidateOptions<TenancyOptions>, IValidateOptions<TenantDbOptions>
{
    public ValidateOptionsResult Validate(string? name, RegistryOptions options) => Result(
        Path.IsPathFullyQualified(options.Path) ? null : $"{RegistryOptions.Section}:Path must be an absolute path.",
        Path.IsPathFullyQualified(options.BackupFolder) ? null : $"{RegistryOptions.Section}:BackupFolder must be an absolute path.",
        Range(options.PollSeconds, 1, 30, $"{RegistryOptions.Section}:PollSeconds"),
        Range(options.FullReloadSeconds, 10, 60, $"{RegistryOptions.Section}:FullReloadSeconds"),
        Range(options.StaleAfterSeconds, 60, 600, $"{RegistryOptions.Section}:StaleAfterSeconds"));

    public ValidateOptionsResult Validate(string? name, TenancyOptions options) =>
        Result(Range(options.DefaultGraceDays, 0, 30, $"{TenancyOptions.Section}:DefaultGraceDays"));

    public ValidateOptionsResult Validate(string? name, TenantDbOptions options) => Result(
        Range(options.ConnectTimeoutSeconds, 3, 30, $"{TenantDbOptions.Section}:ConnectTimeoutSeconds"),
        Range(options.MaxPoolSize, 1, 10, $"{TenantDbOptions.Section}:MaxPoolSize"),
        Range(options.Breaker.FailureThreshold, 1, 10, $"{TenantDbOptions.Section}:Breaker:FailureThreshold"),
        Range(options.Breaker.OpenSeconds, 10, 600, $"{TenantDbOptions.Section}:Breaker:OpenSeconds"),
        Range(options.TestBudgetSeconds, 5, 60, $"{TenantDbOptions.Section}:TestBudgetSeconds"));

    private static string? Range(int value, int min, int max, string setting) =>
        value >= min && value <= max ? null : $"{setting} must be from {min} to {max}.";

    private static ValidateOptionsResult Result(params string?[] errors)
    {
        var found = errors.OfType<string>().ToList();
        return found.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(found);
    }
}
