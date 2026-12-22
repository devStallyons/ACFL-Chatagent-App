using System.Text;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>Reads a SQL password from standard input or a prompt without echo, never from the command line (BR-TEN-E02-04).</summary>
/// <param name="stdin">Standard input for tests; null for the console.</param>
internal sealed class PasswordInput(TextReader? stdin)
{
    // Longer than any valid password, so that a wrong file on standard input is refused and not read to its end.
    private const int MaxRead = 1024;

    /// <summary>Whether somebody can answer a prompt.</summary>
    public bool CanPrompt => stdin is null && !Console.IsInputRedirected;

    /// <summary>All of standard input, without the line break that <c>echo</c> adds.</summary>
    public async Task<SensitiveText> ReadAsync(CancellationToken ct)
    {
        var buffer = new char[MaxRead];
        var length = await (stdin ?? Console.In).ReadBlockAsync(buffer, ct);
        var text = buffer.AsSpan(0, length);
        if (text is [.., '\n'])
        {
            text = text[..^1];
            text = text is [.., '\r'] ? text[..^1] : text;
        }

        var password = new SensitiveText(text.ToString());
        Array.Clear(buffer);
        return password;
    }

    public static SensitiveText Prompt(TextWriter stderr)
    {
        stderr.Write("SQL password: ");
        var text = new StringBuilder();
        while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
        {
            if (key.Key == ConsoleKey.Backspace)
            {
                text.Length = Math.Max(0, text.Length - 1);
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }

        stderr.WriteLine();
        return new(text.ToString());
    }
}
