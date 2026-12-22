namespace Colorfly.Agent.Api.Telemetry;

/// <summary>Identifies this process among all instances and restarts: host name and a random part.</summary>
internal sealed record InstanceId(string Value)
{
    public static InstanceId Create() => new($"{Environment.MachineName}-{Guid.NewGuid().ToString("N")[..8]}");
}
