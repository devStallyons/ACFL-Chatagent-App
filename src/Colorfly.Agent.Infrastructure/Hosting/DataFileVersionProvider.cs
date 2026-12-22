using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Colorfly.Agent.Core.Hosting;

namespace Colorfly.Agent.Infrastructure.Hosting;

/// <summary>
/// Hashes the data folders once, when it is created: the files belong to the image and do not change while it runs.
/// </summary>
public sealed class DataFileVersionProvider : IDataFileVersions
{
    public const string None = "none";

    public DataFileVersionProvider(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        CatalogueVersion = HashFolder(Path.Combine(dataRoot, "catalogue"));
        PromptVersion = HashFolder(Path.Combine(dataRoot, "prompts"));
        ToolsVersion = HashFolder(Path.Combine(dataRoot, "tools"));
    }

    public string CatalogueVersion { get; }

    public string PromptVersion { get; }

    public string ToolsVersion { get; }

    // First 12 hex digits of the SHA-256 over all files in path order: path, then content, each with its length in
    // front, so moving bytes between a name and a content or between two files changes the hash.
    private static string HashFolder(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return None;
        }

        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(file => (File: file, Name: Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/')))
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .ToList();
        if (files.Count == 0)
        {
            return None;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (file, name) in files)
        {
            Append(hash, Encoding.UTF8.GetBytes(name));
            Append(hash, File.ReadAllBytes(file));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset())[..12];
    }

    private static void Append(IncrementalHash hash, byte[] data)
    {
        Span<byte> length = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(length, data.LongLength);
        hash.AppendData(length);
        hash.AppendData(data);
    }
}
