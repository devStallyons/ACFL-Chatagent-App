namespace Colorfly.Agent.Core.Runs;

/// <summary>Identifies one agent run. The client chooses it, a new one for every turn (BR-API-E03-06, BR-API-E03-07).</summary>
public readonly record struct RunId
{
    private readonly string? value;

    /// <exception cref="ArgumentException">Not 8-64 characters of <c>A-Z a-z 0-9 _ -</c>.</exception>
    public RunId(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        this.value = ClientId.IsValid(value) ? value : throw new ArgumentException("Not a valid run id.", nameof(value));
    }

    public string Value => value ?? throw new InvalidOperationException("The run id is not set.");

    public override string ToString() => value ?? string.Empty;
}
