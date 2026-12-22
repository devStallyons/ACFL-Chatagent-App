namespace Colorfly.Agent.Core.Hosting;

/// <summary>
/// Content versions of the data files shipped with this process (E01 §7.5): 12 hex digits,
/// or <c>none</c> when the folder is missing or empty.
/// </summary>
public interface IDataFileVersions
{
    string CatalogueVersion { get; }

    string PromptVersion { get; }

    string ToolsVersion { get; }
}
