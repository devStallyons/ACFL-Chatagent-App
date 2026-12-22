using Colorfly.Agent.Core.Text;

namespace Colorfly.Agent.Core.Audit;

/// <summary>Primary key of an audit record: <c>au_</c> and 26 characters, of which the first 10 are the time (E13 §6).</summary>
public static class AuditId
{
    public static string New(DateTimeOffset now) =>
        $"au_{Crockford32.Encode(now.ToUnixTimeMilliseconds(), 10)}{Crockford32.Random(16)}";
}
