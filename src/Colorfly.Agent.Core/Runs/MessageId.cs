using Colorfly.Agent.Core.Text;

namespace Colorfly.Agent.Core.Runs;

/// <summary>Server-side id of a stored message (E04 §6): a prefix and 130 random bits.</summary>
public static class MessageId
{
    public static string NewUser() => "m_" + Crockford32.Random(26);

    public static string NewAssistant() => "a_" + Crockford32.Random(26);
}
