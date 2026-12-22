namespace Colorfly.Agent.Cli;

/// <summary>Process exit codes of colorfly-admin (E01 §5.2, E02 §5.1).</summary>
public static class ExitCodes
{
    public const int Ok = 0;
    public const int NotReady = 1;
    public const int ValidationFailed = 1;
    public const int NotFound = 2;
    public const int Conflict = 3;
    public const int TestFailed = 4;
    public const int ConfigMissing = 5;
    public const int RegistryUnavailable = 5;
    public const int AuditUnavailable = 6;
    public const int MigrationFailed = 7;
}
