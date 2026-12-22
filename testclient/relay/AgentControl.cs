namespace Colorfly.TestClient.Relay;

/// <summary>What <c>scripts/dev/run-agent.sh</c> says about the agent.</summary>
/// <param name="Request">Id of the last request it carried out, or <c>none</c>.</param>
/// <param name="Phase"><c>starting</c>, <c>running</c>, <c>stopping</c> or <c>stopped</c>.</param>
/// <param name="Model">The model it started the agent with.</param>
internal sealed record AgentState(string Request, string Phase, string Model);

/// <summary>
/// Restarts the agent of the dev container with a chosen model. The relay only leaves a request in a folder that the script
/// watches: the agent itself has no endpoint for this. Development only.
/// </summary>
internal sealed class AgentControl(RelaySettings settings)
{
    /// <summary>The script writes its state every 5 seconds.</summary>
    private static readonly TimeSpan MaxStateAge = TimeSpan.FromSeconds(20);

    /// <summary>The same as in the script. The last one is the model of the product.</summary>
    public static readonly IReadOnlyList<string> Models = ["claude-haiku-5-5", "claude-opus-5-5"];

    /// <summary>Null when nobody would carry out a request.</summary>
    public async Task<AgentState?> ReadAsync(CancellationToken ct)
    {
        if (settings.AgentControlDirectory is not { } directory)
        {
            return null;
        }

        var file = Path.Combine(directory, "state");
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > MaxStateAge)
                {
                    return null;
                }

                return (await File.ReadAllTextAsync(file, ct)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is [var request, var phase, var model]
                    ? new(request, phase, model)
                    : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The script may be replacing the file at this moment.
                if (attempt == 2)
                {
                    return null;
                }

                await Task.Delay(50, ct);
            }
        }
    }

    /// <returns>The id that the state shows once the request is carried out.</returns>
    public async Task<string> RequestRestartAsync(string model, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString();
        var file = Path.Combine(settings.AgentControlDirectory!, "request");
        await File.WriteAllTextAsync(file + ".new", $"{id} {model}\n", ct);
        File.Move(file + ".new", file, overwrite: true);
        return id;
    }
}
