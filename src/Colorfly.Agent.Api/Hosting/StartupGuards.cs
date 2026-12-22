using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Api.Hosting;

/// <summary>Settings that must stop the process before it starts.</summary>
public static class StartupGuards
{
    private const string CertificateSetting = "Colorfly:DataProtection:CertificatePath";
    private const string TestClientSection = "TestClient";

    /// <summary>
    /// Outside Development every connection string must ask for strict TLS (<c>Encrypt=Strict</c>) and none may turn off
    /// the check of the server certificate (BR-OPS-E01-09), and the Data Protection certificate must be configured:
    /// without it no tenant password could be decrypted (E01 §7.2). Whether the file is usable decides readiness.
    /// Settings of the web test client mean that a development configuration is in use (BR-SEC-E15-12). Every refusal
    /// is one line <c>security.config_refused</c> on the error output, because there is no log yet.
    /// </summary>
    /// <exception cref="InvalidOperationException">Names the setting, never its value.</exception>
    public static void Validate(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (environment.IsDevelopment())
        {
            return;
        }

        // The migrator login is only for the migration: without it, its connection string is not even read.
        var migrates = InstanceStartup.MigratesOnStartup(configuration, environment);
        foreach (var connection in configuration.GetSection("ConnectionStrings").GetChildren())
        {
            if (!migrates && connection.Key.Equals(InstanceStartup.MigratorConnection, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(connection.Value))
            {
                Validate(connection.Path, connection.Value);
            }
        }

        if (string.IsNullOrWhiteSpace(configuration[CertificateSetting]))
        {
            throw Refuse("CERTIFICATE_MISSING", $"{CertificateSetting} is not set; it may only be missing in Development.");
        }

        if (configuration.GetSection(TestClientSection).GetChildren().FirstOrDefault() is { } testClient)
        {
            throw Refuse("TEST_CLIENT", $"{testClient.Path} is set; the web test client is allowed in Development only.");
        }
    }

    private static InvalidOperationException Refuse(string code, string message)
    {
        Console.Error.WriteLine($"security.config_refused {code}: {message}");
        return new(message);
    }

    private static void Validate(string setting, string connectionString)
    {
        // SqlClient's own parser, so every spelling it accepts counts, and the same default for what is missing.
        SqlConnectionStringBuilder parsed;
        try
        {
            parsed = new SqlConnectionStringBuilder(connectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            // Without the inner exception: its message can quote the connection string.
            throw Refuse("CONNECTION_STRING", $"{setting} is not a valid connection string.");
        }

        if (parsed.TrustServerCertificate)
        {
            throw Refuse("TRUST_SERVER_CERTIFICATE", $"{setting} contains TrustServerCertificate=true, which is allowed in Development only.");
        }

        if (parsed.Encrypt != SqlConnectionEncryptOption.Strict)
        {
            throw Refuse("ENCRYPTION", $"{setting} must contain Encrypt=Strict; anything else is allowed in Development only.");
        }
    }
}
