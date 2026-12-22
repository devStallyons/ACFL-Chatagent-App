namespace Colorfly.Agent.Core.Tenancy;

/// <summary>
/// A password or secret on its way through the code. Printing, logging or serialising it shows nothing; only
/// <see cref="Reveal"/> gives the value.
/// </summary>
public sealed class SensitiveText(string value)
{
    private readonly string value = value ?? throw new ArgumentNullException(nameof(value));

    /// <summary>The plain value. Never log it or put it into an exception.</summary>
    public string Reveal() => value;

    public override string ToString() => "***";
}
