using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Scope;

/// <summary>Section <c>Colorfly:Security:Scope</c> (E15 §7).</summary>
internal sealed class ScopeOptions
{
    public const string Section = "Colorfly:Security:Scope";

    /// <summary>How long a resolved scope is used again for the same tenant, user and role; 0 reads it for every run.</summary>
    public int CacheSeconds { get; set; } = 300;

    /// <summary>
    /// User codes that may be <c>ADMIN</c> and see all rows, by tenant identifier (<c>tn_...</c>). A tenant that is not
    /// listed has no administrators (DR-0234).
    /// </summary>
    public Dictionary<string, string[]> AdminAllowList { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed partial class ScopeOptionsValidator : IValidateOptions<ScopeOptions>
{
    public ValidateOptionsResult Validate(string? name, ScopeOptions options)
    {
        var errors = new List<string>();
        if (options.CacheSeconds is < 0 or > 900)
        {
            errors.Add($"{ScopeOptions.Section}:CacheSeconds must be from 0 to 900.");
        }

        foreach (var (tenant, codes) in options.AdminAllowList)
        {
            if (!TenantIdentifier.IsValid(tenant))
            {
                errors.Add($"{ScopeOptions.Section}:AdminAllowList: '{tenant}' is not a tenant identifier.");
            }

            if (codes.Any(code => code is null || !UserCode().IsMatch(code)))
            {
                errors.Add($"{ScopeOptions.Section}:AdminAllowList:{tenant} has a code that no user can have.");
            }
        }

        return errors.Count > 0 ? ValidateOptionsResult.Fail(errors) : ValidateOptionsResult.Success;
    }

    /// <summary>The same as for the header with the user code.</summary>
    [GeneratedRegex(@"\A[A-Za-z0-9._:/-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UserCode();
}
