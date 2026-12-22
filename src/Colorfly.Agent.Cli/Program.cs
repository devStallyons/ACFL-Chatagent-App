namespace Colorfly.Agent.Cli;

// Not top-level statements: ASP.NET Core would generate a second public class Program next to that of the API.
internal static class EntryPoint
{
    public static Task<int> Main(string[] args) => CliApp.InvokeAsync(args, Console.Out, Console.Error, CancellationToken.None);
}
