using System.Reflection;

namespace Colorfly.TestClient.Relay;

/// <summary>Version of the test client without the source revision, which would not fit X-Colorfly-Client.</summary>
internal sealed class RelayVersion
{
    public string Value { get; } =
        (typeof(RelayVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];
}
