using System.Text.Json.Serialization;

namespace Colorfly.Agent.Core.Privacy;

/// <summary>Kind of personal data of a column (E06 <c>piiKind</c>, E15 BR-SEC-E15-06); decides its token and its mask.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PiiKind>))]
public enum PiiKind
{
    [JsonStringEnumMemberName("name")]
    Name,

    [JsonStringEnumMemberName("phone")]
    Phone,

    [JsonStringEnumMemberName("email")]
    Email,

    [JsonStringEnumMemberName("address")]
    Address,

    [JsonStringEnumMemberName("govId")]
    GovId,

    /// <summary>Anything else, and every column whose kind is not known (fail safe, E15 §3.4 step 1).</summary>
    [JsonStringEnumMemberName("other")]
    Other,
}

public static class PiiKinds
{
    /// <summary>The kind as a token and <c>schema/ai-views.yaml</c> write it.</summary>
    public static string NameOf(PiiKind kind) => kind switch
    {
        PiiKind.Name => "name",
        PiiKind.Phone => "phone",
        PiiKind.Email => "email",
        PiiKind.Address => "address",
        PiiKind.GovId => "govId",
        _ => "other",
    };

    /// <summary>The kind of a name of <c>schema/ai-views.yaml</c> or of a token; null for <c>none</c>, anything unknown is <see cref="PiiKind.Other"/>.</summary>
    public static PiiKind? Parse(string? name) => name switch
    {
        null or "" or "none" => null,
        "name" => PiiKind.Name,
        "phone" => PiiKind.Phone,
        "email" => PiiKind.Email,
        "address" => PiiKind.Address,
        "govId" or "govtId" => PiiKind.GovId,
        _ => PiiKind.Other,
    };
}
