using System.Text.Json.Serialization;

namespace Colorfly.Agent.Core.Runs.Events;

/// <summary>
/// Value of a <c>colorfly.*</c> event (E03 §5.5). The property names and types are the wire contract: within <c>/v1</c>
/// only optional fields may be added. A null is sent as null where the contract allows it, and optional fields that
/// cannot be null are left out.
/// </summary>
public abstract record RunPart
{
    /// <summary>Name of the event, for example <c>colorfly.table</c>.</summary>
    [JsonIgnore]
    public abstract string EventName { get; }
}

/// <summary>Scale in which a money column is shown; the values themselves stay in rupees (DR-0220).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DisplayScale>))]
public enum DisplayScale
{
    /// <summary>Crore, 10,000,000 rupees.</summary>
    Cr,

    /// <summary>100,000 rupees.</summary>
    [JsonStringEnumMemberName("lakh")]
    Lakh,

    INR,
}
