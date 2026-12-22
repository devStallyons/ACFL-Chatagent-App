namespace Colorfly.Agent.Core.Tenancy;

/// <summary>Life cycle of a tenant (E02 §8.1). <see cref="Deleted"/> is final.</summary>
public enum TenantStatus
{
    Enabled,
    Disabled,
    Deleted,
}

/// <summary>TLS mode of the connection to the tenant database (BR-TEN-E02-05). Nothing weaker exists.</summary>
public enum SqlEncryptMode
{
    /// <summary>TLS from the first byte (TDS 8.0); needs SQL Server 2022 or later.</summary>
    Strict,

    /// <summary>TLS after the first handshake; the certificate is checked as well.</summary>
    Mandatory,
}
