using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Hosting;

/// <summary>Section <c>Colorfly:Shutdown</c> (E01 §7.6).</summary>
public sealed class ShutdownOptions
{
    public const string Section = "Colorfly:Shutdown";

    /// <summary>How long runs in progress may go on after the stop signal before they are cancelled.</summary>
    public int RunDrainSeconds { get; set; } = 25;
}

internal sealed class ShutdownOptionsValidator(IOptions<HostOptions> host) : IValidateOptions<ShutdownOptions>
{
    public ValidateOptionsResult Validate(string? name, ShutdownOptions options)
    {
        var errors = new List<string>();
        var timeout = host.Value.ShutdownTimeout;
        if (timeout < TimeSpan.FromSeconds(10) || timeout > TimeSpan.FromSeconds(60))
        {
            errors.Add("HostOptions:ShutdownTimeout must be from 00:00:10 to 00:01:00.");
        }

        if (options.RunDrainSeconds is < 5 or > 55)
        {
            errors.Add($"{ShutdownOptions.Section}:RunDrainSeconds must be from 5 to 55.");
        }

        if (TimeSpan.FromSeconds(options.RunDrainSeconds) >= timeout)
        {
            errors.Add($"{ShutdownOptions.Section}:RunDrainSeconds must be less than HostOptions:ShutdownTimeout.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
