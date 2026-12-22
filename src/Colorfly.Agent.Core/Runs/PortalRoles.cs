namespace Colorfly.Agent.Core.Runs;

/// <summary>The portal roles a client may assert, exactly as written here (BR-API-E03-04).</summary>
public static class PortalRoles
{
    private static readonly string[] Roles = ["ADMIN", "SH", "BM", "ZM", "ZSM", "ASM", "ABM", "SO", "TSE", "MDD", "SMD", "DEALER"];

    public static IReadOnlyList<string> All => Roles;

    public static bool IsKnown(string value) => Array.IndexOf(Roles, value) >= 0;
}
