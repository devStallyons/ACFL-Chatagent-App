using Colorfly.Agent.Core.Audit;
using Microsoft.Extensions.Configuration;

namespace Colorfly.Agent.Infrastructure.Audit;

/// <summary>Section <c>Audit</c> (E13 §7): the tamper evidence of the audit tables.</summary>
public sealed class AuditOptions
{
    public const string Section = "Audit";

    /// <summary><c>auto</c> (ledger on SQL Server 2022 or later, else hash chain), <c>ledger</c> or <c>hashchain</c> [DR-0085].</summary>
    public AuditMode Mode { get; set; } = AuditMode.Auto;

    /// <summary>Folder on the backup volume, outside the agent DB, for the daily digest (BR-AUD-E13-06).</summary>
    public string DigestFolder { get; set; } = "/backups/ledger";

    /// <summary>The mode of a configuration; an unknown value is <see cref="AuditMode.Auto"/>, which the startup check reports.</summary>
    public static AuditMode ModeOf(IConfiguration configuration) =>
        Enum.TryParse<AuditMode>(configuration[$"{Section}:{nameof(Mode)}"], ignoreCase: true, out var mode) && Enum.IsDefined(mode) ? mode : AuditMode.Auto;
}
