namespace Colorfly.Agent.Core.Tenancy;

public sealed record AddTenant
{
    public required string Name { get; init; }

    public required string Host { get; init; }

    public int Port { get; init; } = 1433;

    public required string Database { get; init; }

    public required string Username { get; init; }

    public required SensitiveText Password { get; init; }

    public required SqlEncryptMode Encrypt { get; init; }

    public string? HostNameInCertificate { get; init; }

    /// <summary>Encrypted, but without a check of the server certificate (client decision of 2026-12-17). Needs Mandatory.</summary>
    public bool TrustServerCertificate { get; init; }

    /// <summary>Creates the tenant untested and therefore disabled.</summary>
    public bool SkipTest { get; init; }
}

/// <summary>Fields that are null stay as they are.</summary>
public sealed record UpdateTenant
{
    public string? Name { get; init; }

    public string? Host { get; init; }

    public int? Port { get; init; }

    public string? Database { get; init; }

    public string? Username { get; init; }

    public SensitiveText? Password { get; init; }

    public SqlEncryptMode? Encrypt { get; init; }

    /// <summary>An empty text removes the name.</summary>
    public string? HostNameInCertificate { get; init; }

    /// <summary>See <see cref="AddTenant.TrustServerCertificate"/>.</summary>
    public bool? TrustServerCertificate { get; init; }

    /// <summary>The setting <c>budget.monthlyUsd</c> (E02 §6.2).</summary>
    public decimal? MonthlyBudgetUsd { get; init; }

    /// <summary>The setting <c>evalSnapshotId</c> (E14 §3.4). An empty text removes it.</summary>
    public string? EvalSnapshotId { get; init; }

    /// <summary>The setting <c>channels</c> of E10: <c>email</c> and <c>whatsapp</c>. Empty turns deliveries off.</summary>
    public IReadOnlyList<string>? DeliveryChannels { get; init; }

    /// <summary>The setting <c>whatsappMode</c> of E10: <c>document</c> or <c>link</c>.</summary>
    public string? WhatsAppMode { get; init; }

    /// <summary>The setting <c>whatsappAllowPii</c> of E10.</summary>
    public bool? WhatsAppAllowPii { get; init; }

    /// <summary><c>--setting key=value</c> with the keys of <see cref="TenantSettingKeys"/> (E02 §6.2, FR-TEN-014), as typed.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Settings { get; init; } = [];

    /// <summary><c>--unset key</c>: back to the default.</summary>
    public IReadOnlyList<string> Unset { get; init; } = [];

    public bool SkipTest { get; init; }
}

/// <param name="Identifier">The new public identifier.</param>
/// <param name="Secret">The new secret. This is the only time it exists outside the client app.</param>
/// <param name="Status"><c>Enabled</c>, or <c>Disabled</c> without a test.</param>
/// <param name="Test">Null when the test was skipped.</param>
public sealed record TenantCreated(string Identifier, SensitiveText Secret, TenantStatus Status, ConnectionTestReport? Test);

/// <param name="Tenant">The tenant after the change.</param>
/// <param name="ChangedFields">Names of the changed fields; empty when every value was the same as before.</param>
/// <param name="Test">Null when no connection field changed or the test was skipped.</param>
public sealed record TenantUpdated(TenantDetail Tenant, IReadOnlyList<string> ChangedFields, ConnectionTestReport? Test);

/// <param name="Secret">The new secret. This is the only time it exists outside the client app.</param>
/// <param name="PreviousValidUntil">End of the grace period; null when the old secret is invalid at once.</param>
public sealed record SecretRotated(SensitiveText Secret, DateTimeOffset? PreviousValidUntil);

public sealed record TenantSummary(
    string Identifier,
    string Name,
    TenantStatus Status,
    string Host,
    string Database,
    DateTimeOffset? LastTestAt,
    ConnectionCheckStatus? LastTestOverall,
    DateTimeOffset CreatedAt);

/// <summary>Everything about a tenant that is not secret.</summary>
public sealed record TenantDetail
{
    public required Guid TenantId { get; init; }

    public required string Identifier { get; init; }

    public required string Name { get; init; }

    public required TenantStatus Status { get; init; }

    public string? StatusReason { get; init; }

    public required string Host { get; init; }

    public required int Port { get; init; }

    public required string Database { get; init; }

    public required string Username { get; init; }

    public required SqlEncryptMode Encrypt { get; init; }

    public string? HostNameInCertificate { get; init; }

    /// <summary>The server certificate is not checked.</summary>
    public bool TrustServerCertificate { get; init; }

    public required TenantSettings Settings { get; init; }

    public DateTimeOffset? SecretSetAt { get; init; }

    public DateTimeOffset? PreviousValidUntil { get; init; }

    public ConnectionTestReport? LastTest { get; init; }

    /// <summary>Breaker in this process; null where no tenant connections are opened, as in the CLI.</summary>
    public BreakerState? Breaker { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required string CreatedBy { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public required string UpdatedBy { get; init; }

    public DateTimeOffset? DeletedAt { get; init; }

    public required long RowVersion { get; init; }
}
