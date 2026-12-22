using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>
/// The Data Protection keys that encrypt the SQL passwords (E02 §7.2). They lie outside the registry folder and are
/// themselves encrypted with a certificate. Without a usable certificate no key is ever created or stored.
/// </summary>
internal sealed class KeyRing
{
    public const string Section = "Colorfly:DataProtection";

    private const string DefaultPath = "/var/lib/colorfly/keys";

    private readonly string path;
    private readonly string? certificateProblem;
    private volatile bool checkedOnce;

    private KeyRing(string path, string? certificateProblem)
    {
        this.path = path;
        this.certificateProblem = certificateProblem;
    }

    /// <summary>Registers Data Protection. Does not fail on a missing or wrong certificate: <see cref="EnsureUsable"/> reports it.</summary>
    public static void AddTo(IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(Section);
        var path = section["KeyRingPath"] is { Length: > 0 } configured ? configured : DefaultPath;
        string? problem = null;
        var current = Load(section, ref problem);
        var previous = section.GetSection("PreviousCertificates").GetChildren()
            .Select(s => Load(s, ref problem)).OfType<X509Certificate2>().ToArray();

        services.AddSingleton(new KeyRing(path, problem));
        var protection = services.AddDataProtection().SetApplicationName("colorfly-aiagent");
        if (problem is null && current is not null)
        {
            protection.ProtectKeysWithCertificate(current).UnprotectKeysWithAnyCertificate([current, .. previous]);
        }
        else
        {
            protection.DisableAutomaticKeyGeneration(); // the key would be stored in plain text
        }

        services.AddSingleton<IConfigureOptions<KeyManagementOptions>>(sp => new ConfigureOptions<KeyManagementOptions>(
            options => options.XmlRepository = new PrivateXmlRepository(path, sp.GetRequiredService<ILoggerFactory>())));
    }

    /// <summary>Checks once; after the first success, callers on the hot path do not look at the folder again.</summary>
    /// <exception cref="RegistryException">The certificate is missing or wrong, or other users can access the keys.</exception>
    public void EnsureUsable()
    {
        if (checkedOnce)
        {
            return;
        }

        Check();
        checkedOnce = true;
    }

    /// <summary>
    /// Checks the certificate and the folder now, whatever an earlier check found: readiness must see a key ring that has
    /// become unusable while the instance runs (E01 §5.1, TC-OPS-031).
    /// </summary>
    /// <exception cref="RegistryException">The certificate is missing or wrong, or the keys are not private or not readable.</exception>
    public void Check()
    {
        if (certificateProblem is not null)
        {
            throw new RegistryException(RegistryProblem.Refused, certificateProblem);
        }

        IReadOnlyList<string> problems;
        try
        {
            problems = PrivateFiles.FindProblems(path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new RegistryException(RegistryProblem.Refused, "The key ring is not readable.");
        }

        if (problems.Count > 0)
        {
            throw new RegistryException(RegistryProblem.Refused, $"The key ring is not private: {string.Join(' ', problems)}");
        }
    }

    private static X509Certificate2? Load(IConfigurationSection section, ref string? problem)
    {
        var setting = $"{section.Path}:CertificatePath";
        if (section["CertificatePath"] is not { Length: > 0 } file)
        {
            problem ??= $"{setting} is not set.";
            return null;
        }

        try
        {
            var certificate = X509CertificateLoader.LoadPkcs12FromFile(file, section["CertificatePassword"]);
            if (certificate.HasPrivateKey)
            {
                return certificate;
            }

            certificate.Dispose();
            problem ??= $"{setting}: the file has no private key.";
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            problem ??= $"{setting}: the file cannot be read, or the password is wrong.";
        }

        return null;
    }

    /// <summary>The framework's repository, but key files are only readable by the user of the agent (0600).</summary>
    private sealed class PrivateXmlRepository(string path, ILoggerFactory loggers)
        : FileSystemXmlRepository(CreateFolder(path), loggers)
    {
        public override void StoreElement(XElement element, string friendlyName)
        {
            ArgumentNullException.ThrowIfNull(element);
            if (OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("The key ring needs Unix file permissions; run the agent in its container.");
            }

            var name = friendlyName.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? friendlyName : Guid.NewGuid().ToString();
            var target = Path.Combine(Directory.FullName, name + ".xml");
            var temporary = Path.Combine(Directory.FullName, Guid.NewGuid() + ".tmp");
            try
            {
                using (var file = new FileStream(temporary, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                }))
                {
                    element.Save(file);
                    file.Flush(flushToDisk: true);
                }

                File.Move(temporary, target, overwrite: true); // readers never see half a file
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        private static DirectoryInfo CreateFolder(string path) => OperatingSystem.IsWindows()
            ? throw new PlatformNotSupportedException("The key ring needs Unix file permissions; run the agent in its container.")
            : System.IO.Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
