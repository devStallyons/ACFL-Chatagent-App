using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Colorfly.Agent.Core.Runs.Events;

/// <summary>Times on the wire are UTC with a <c>Z</c>, for example <c>2026-12-17T05:12:00Z</c>; the default would write <c>+00:00</c>.</summary>
internal sealed class UtcSecondsConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetDateTimeOffset();

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
    }
}
