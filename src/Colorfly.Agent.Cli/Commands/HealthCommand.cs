using System.CommandLine;
using System.Text.Json;

namespace Colorfly.Agent.Cli.Commands;

/// <summary><c>health</c>: prints the readiness JSON of the admin listener; exit 0 ready, 1 not ready (E01 §5.2).</summary>
internal static class HealthCommand
{
    // The agent answers within 3 s even when its database does not (AC-E01-15).
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public static Command Create()
    {
        var command = new Command("health", "Show whether the agent is ready (admin listener)")
        {
            new Option<string>("--url")
            {
                Description = "Base URL of the admin listener",
                DefaultValueFactory = _ => "http://localhost:8081",
            },
        };
        command.SetAction(HealthAsync);
        return command;
    }

    private static async Task<int> HealthAsync(ParseResult result, CancellationToken ct)
    {
        var (stdout, stderr) = (result.InvocationConfiguration.Output, result.InvocationConfiguration.Error);
        var url = result.GetValue<string>("--url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var baseUrl) || baseUrl.Scheme is not ("http" or "https"))
        {
            await stderr.WriteLineAsync("--url must be an absolute http or https URL.");
            return ExitCodes.NotReady;
        }

        var ready = new Uri(baseUrl, "/health/ready");
        string body;
        bool success;
        try
        {
            // The admin listener is on the private network: no proxy.
            using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { Timeout = Timeout };
            using var response = await client.GetAsync(ready, ct);
            body = await response.Content.ReadAsStringAsync(ct);
            success = response.IsSuccessStatusCode;
        }
        catch (HttpRequestException ex)
        {
            await stderr.WriteLineAsync($"NOT_READY: {ready}: {ex.Message}");
            return ExitCodes.NotReady;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            await stderr.WriteLineAsync($"NOT_READY: {ready}: no answer within {Timeout.TotalSeconds} s");
            return ExitCodes.NotReady;
        }

        if (ReadStatus(body) is not { } status)
        {
            await stderr.WriteLineAsync($"NOT_READY: {ready}: the answer is not the readiness JSON of the agent");
            return ExitCodes.NotReady;
        }

        await stdout.WriteLineAsync(body);
        return success && status == "ready" ? ExitCodes.Ok : ExitCodes.NotReady;
    }

    private static string? ReadStatus(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("status", out var status)
                && status.ValueKind == JsonValueKind.String
                ? status.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
