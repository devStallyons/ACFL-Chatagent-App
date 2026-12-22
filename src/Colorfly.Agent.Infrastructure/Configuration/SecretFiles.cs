using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.KeyPerFile;
using Microsoft.Extensions.FileProviders;

namespace Colorfly.Agent.Infrastructure.Configuration;

/// <summary>
/// Reads secrets from files: the name of the file is the setting, for example
/// <c>Colorfly__Security__SecretPeppers__1</c>, and the content is its value. Other files in the folder are ignored.
/// </summary>
public static class SecretFiles
{
    public const string PathSetting = "Colorfly:SecretsPath";

    private const string DefaultPath = "/run/secrets";

    /// <summary>The key of the admin key hashes, <c>Admin:KeyPepper</c> (E14 §7.1).</summary>
    private const string AdminPepperFile = "Admin__KeyPepper";

    /// <summary>
    /// Adds the files of the folder <c>Colorfly:SecretsPath</c> (default <c>/run/secrets</c>) with the lowest priority, so
    /// an environment variable still wins. A missing folder is no error.
    /// </summary>
    public static void AddSecretFiles(this IConfigurationManager configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var path = configuration[PathSetting] is { Length: > 0 } configured ? configured : DefaultPath;
        if (!Directory.Exists(path))
        {
            return;
        }

        configuration.Sources.Insert(0, new KeyPerFileConfigurationSource
        {
            FileProvider = new PhysicalFileProvider(Path.GetFullPath(path)),
            Optional = true,
            IgnoreCondition = name => !name.StartsWith("Colorfly__", StringComparison.Ordinal)
                && !name.StartsWith("ConnectionStrings__", StringComparison.Ordinal)
                && !name.Equals(AdminPepperFile, StringComparison.Ordinal),
        });
    }
}
