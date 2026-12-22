using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Colorfly.Agent.Catalogue.Bundles;

/// <summary><c>manifest.json</c> of a bundle: what CI built it from, and the SHA-256 of every other file (E14 §3.3 step 2).</summary>
/// <param name="Version">Semver of <c>catalogue.yaml</c>.</param>
/// <param name="GitSha">Commit, 7-40 hex digits.</param>
/// <param name="Files">Path in the zip (with <c>/</c>) and the lower-case hex SHA-256 of its bytes.</param>
public sealed record BundleManifest(string Version, string GitSha, IReadOnlyDictionary<string, string> Files);

/// <summary>A bundle that cannot be used. Nothing was stored.</summary>
/// <param name="field">The field of the admin API: <c>bundle</c>, or a field of the manifest.</param>
/// <param name="message">Starts with the reason, for example <c>bundle_corrupt</c> or <c>too_large</c>.</param>
public sealed class CatalogueBundleException(string field, string message) : Exception(message)
{
    public const string Corrupt = "bundle_corrupt";
    public const string TooLarge = "too_large";

    public string Field { get; } = field;
}

/// <summary>A bundle whose manifest matches its files.</summary>
public sealed class OpenedBundle
{
    internal OpenedBundle(BundleManifest manifest, string sha256, IReadOnlyDictionary<string, byte[]> files)
    {
        Manifest = manifest;
        Sha256 = sha256;
        Files = files;
        Version = CatalogueBundle.VersionOf(manifest.Version, manifest.GitSha, sha256);
    }

    public BundleManifest Manifest { get; }

    /// <summary>Lower-case hex SHA-256 of the whole zip.</summary>
    public string Sha256 { get; }

    /// <summary><c>&lt;semver&gt;+&lt;gitsha7&gt;.&lt;sha256-12&gt;</c> (E06 §7.3).</summary>
    public string Version { get; }

    public IReadOnlyDictionary<string, byte[]> Files { get; }

    /// <summary>Writes the files (without the manifest) into an empty or new folder.</summary>
    public void ExtractTo(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        foreach (var (path, bytes) in Files)
        {
            var target = Path.GetFullPath(Path.Combine(folder, path));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, bytes);
        }
    }
}

/// <summary>Builds and opens catalogue bundles: a zip of the catalogue folder and <c>manifest.json</c> (E14 §3.3, E06 §3.4).</summary>
public static partial class CatalogueBundle
{
    public const string ManifestFile = "manifest.json";

    /// <summary>Default of <c>Catalogue:MaxBundleBytes</c>: 10 MB, and exactly that many bytes are still accepted.</summary>
    public const long DefaultMaxBytes = 10L * 1024 * 1024;

    private const int MaxFiles = 5_000;
    private const long MaxUnpackedBytes = 64L * 1024 * 1024;

    /// <summary>The same date for every file: the same folder and commit give the same bytes, and so the same version.</summary>
    private static readonly DateTimeOffset FixedTime = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The version that runs and <c>/version</c> show.</summary>
    public static string VersionOf(string semver, string gitSha, string sha256)
    {
        ArgumentNullException.ThrowIfNull(gitSha);
        ArgumentNullException.ThrowIfNull(sha256);
        return $"{semver}+{gitSha[..7].ToLowerInvariant()}.{sha256[..12]}";
    }

    /// <summary>Zips a catalogue folder with its manifest, as CI does for every tagged commit.</summary>
    /// <param name="folder">The folder with <c>catalogue.yaml</c>.</param>
    /// <param name="gitSha">The commit.</param>
    /// <param name="output">Where the zip goes.</param>
    /// <exception cref="ArgumentException">The commit is no hex SHA, or the folder has no version.</exception>
    public static void Build(string folder, string gitSha, Stream output)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(output);
        if (!GitSha().IsMatch(gitSha ?? ""))
        {
            throw new ArgumentException("The git SHA must have 7-40 hex digits.", nameof(gitSha));
        }

        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(file => (File: file, Name: Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/')))
            .Where(file => !file.Name.Split('/').Any(part => part.StartsWith('.')) && file.Name != ManifestFile)
            .OrderBy(file => file.Name, StringComparer.Ordinal)
            .Select(file => (file.Name, Bytes: File.ReadAllBytes(file.File)))
            .ToList();
        var header = files.Find(file => file.Name == Loading.CatalogueReader.HeaderFile).Bytes
            ?? throw new ArgumentException("The folder has no catalogue.yaml.", nameof(folder));
        var semver = SemverLine().Match(System.Text.Encoding.UTF8.GetString(header)) is { Success: true } line
            ? line.Groups[1].Value
            : throw new ArgumentException("catalogue.yaml has no version.", nameof(folder));

        var manifest = new BundleManifest(
            semver, gitSha!.ToLowerInvariant(), files.ToDictionary(file => file.Name, file => Convert.ToHexStringLower(SHA256.HashData(file.Bytes)), StringComparer.Ordinal));
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        Add(ManifestFile, JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
        foreach (var (name, bytes) in files)
        {
            Add(name, bytes);
        }

        void Add(string name, byte[] bytes)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            entry.LastWriteTime = FixedTime;
            using var stream = entry.Open();
            stream.Write(bytes);
        }
    }

    /// <summary>Checks the zip against its manifest (E14 §3.3 step 4).</summary>
    /// <exception cref="CatalogueBundleException">Corrupt, or a manifest field is wrong.</exception>
    public static OpenedBundle Open(byte[] bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bundle));
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        byte[]? manifestBytes = null;
        try
        {
            using var zip = new ZipArchive(new MemoryStream(bundle, writable: false), ZipArchiveMode.Read);
            if (zip.Entries.Count > MaxFiles)
            {
                throw Corrupt($"it has more than {MaxFiles} files");
            }

            long unpacked = 0;
            foreach (var entry in zip.Entries.Where(entry => !entry.FullName.EndsWith('/')))
            {
                var name = entry.FullName;
                if (!SafePath().IsMatch(name) || name.Split('/').Any(part => part is "." or ".."))
                {
                    throw Corrupt("a file has a path that is not allowed");
                }

                unpacked += entry.Length;
                if (unpacked > MaxUnpackedBytes)
                {
                    throw Corrupt("it unpacks to more than 64 MB");
                }

                using var stream = entry.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                if (name == ManifestFile)
                {
                    manifestBytes = copy.ToArray();
                }
                else if (!files.TryAdd(name, copy.ToArray()))
                {
                    throw Corrupt("a file is in it twice");
                }
            }
        }
        catch (InvalidDataException)
        {
            throw Corrupt("it is not a readable zip file");
        }

        var manifest = ReadManifest(manifestBytes ?? throw Corrupt($"it has no {ManifestFile}"));
        foreach (var (name, bytes) in files)
        {
            if (!manifest.Files.TryGetValue(name, out var expected))
            {
                throw Corrupt($"{name} is not in the manifest");
            }

            if (!string.Equals(expected, Convert.ToHexStringLower(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase))
            {
                throw Corrupt($"{name} does not have the hash of the manifest");
            }
        }

        if (manifest.Files.Keys.FirstOrDefault(name => !files.ContainsKey(name)) is { } missing)
        {
            throw Corrupt($"{missing} is in the manifest but not in the zip");
        }

        return new(manifest with { GitSha = manifest.GitSha.ToLowerInvariant() }, sha256, files);
    }

    private static BundleManifest ReadManifest(byte[] bytes)
    {
        BundleManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<BundleManifest>(bytes, Json);
        }
        catch (JsonException)
        {
            throw Corrupt($"{ManifestFile} is not valid JSON");
        }

        if (manifest?.Files is null || manifest.Version is null || manifest.GitSha is null)
        {
            throw Corrupt($"{ManifestFile} needs version, gitSha and files");
        }

        if (!Semver().IsMatch(manifest.Version))
        {
            throw new CatalogueBundleException("manifest.version", "must be a version MAJOR.MINOR.PATCH");
        }

        return GitSha().IsMatch(manifest.GitSha) ? manifest : throw new CatalogueBundleException("manifest.gitSha", "must have 7-40 hex digits");
    }

    private static CatalogueBundleException Corrupt(string detail) => new("bundle", $"{CatalogueBundleException.Corrupt}: {detail}");

    [GeneratedRegex(@"\A[0-9a-fA-F]{7,40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex GitSha();

    [GeneratedRegex(@"\A\d{1,5}\.\d{1,5}\.\d{1,5}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Semver();

    [GeneratedRegex(@"^version:\s*['""]?([^'""\s#]+)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SemverLine();

    [GeneratedRegex(@"\A[A-Za-z0-9_\-.]+(/[A-Za-z0-9_\-.]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafePath();
}
