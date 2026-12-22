using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Hosting;

/// <summary>Ports of the two listeners, section <c>Colorfly:Listeners</c>.</summary>
public sealed class ListenerOptions
{
    public const string Section = "Colorfly:Listeners";

    /// <summary>Public API, reachable by clients.</summary>
    public int PublicPort { get; set; } = 8080;

    /// <summary>Admin API, reachable from the private network only ([DR-0081]).</summary>
    public int AdminPort { get; set; } = 8081;
}

internal sealed class ListenerOptionsValidator : IValidateOptions<ListenerOptions>
{
    public ValidateOptionsResult Validate(string? name, ListenerOptions options)
    {
        var errors = new List<string>();
        if (options.PublicPort is < 1 or > 65535)
        {
            errors.Add($"{ListenerOptions.Section}:PublicPort must be a port from 1 to 65535.");
        }

        if (options.AdminPort is < 1 or > 65535)
        {
            errors.Add($"{ListenerOptions.Section}:AdminPort must be a port from 1 to 65535.");
        }

        if (options.PublicPort == options.AdminPort)
        {
            errors.Add($"{ListenerOptions.Section}:PublicPort and {ListenerOptions.Section}:AdminPort must differ.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
