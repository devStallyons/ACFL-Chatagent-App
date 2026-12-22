using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Colorfly.Agent.Infrastructure.Hosting;

/// <summary>
/// The data files of the agent: <c>prompts</c>, <c>tools</c>, <c>guard</c> and <c>catalogue</c>. Every error is an
/// <see cref="InvalidOperationException"/> that names the file.
/// </summary>
/// <param name="root">Setting <c>Colorfly:DataRoot</c>.</param>
internal sealed partial class DataFolder(string root)
{
    public const string Setting = "Colorfly:DataRoot";

    public const string Default = "/app/data";

    /// <param name="file">Path below the root.</param>
    public string Read(string file) => ReadFile(Path.Combine(root, file), file);

    /// <summary>Reads YAML with names in snake_case. An unknown field is an error.</summary>
    public T ReadYaml<T>(string file)
    {
        try
        {
            return new DeserializerBuilder().WithNamingConvention(UnderscoredNamingConvention.Instance).WithDuplicateKeyChecking().Build()
                .Deserialize<T>(Read(file)) ?? throw Problem(file, "it is empty");
        }
        catch (YamlException ex)
        {
            throw Problem(file, $"line {ex.Start.Line} is not valid");
        }
    }

    /// <summary>Reads a prompt without its first line, which has the version.</summary>
    public (string Version, string Text) ReadPrompt(string file)
    {
        var text = Read(file);
        var header = VersionHeader().Match(text);
        return header.Success ? (header.Groups[1].Value, text[header.Length..].Trim()) : throw Problem(file, "the first line must be <!-- version: vMAJOR.MINOR -->");
    }

    public static string ReadFile(string path, string name)
    {
        try
        {
            return File.ReadAllText(path).ReplaceLineEndings("\n"); // the same text whatever the checkout did
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"{name} cannot be read from {path}. Is {Setting} right?");
        }
    }

    public static InvalidOperationException Problem(string file, string problem) => new($"{file}: {problem}.");

    [GeneratedRegex(@"\A<!-- version: (v\d+\.\d+) -->\n", RegexOptions.CultureInvariant)]
    private static partial Regex VersionHeader();
}
