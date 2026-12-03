using System.Text.Json;
using System.Text.Json.Serialization;

namespace KorridorX.Providers.Remittance.Blaaiz.Models;

[JsonConverter(typeof(BlaaizTinPresenceConverter))]
public enum BlaaizTinPresence { Unknown = 0, Missing = 1, Present = 2 }

public sealed class BlaaizTinPresenceConverter : JsonConverter<BlaaizTinPresence>
{
    public override bool HandleNull => true;

    public override BlaaizTinPresence Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return BlaaizTinPresence.Missing;
        if (reader.TokenType == JsonTokenType.String)
            return string.IsNullOrWhiteSpace(reader.GetString()) ? BlaaizTinPresence.Unknown : BlaaizTinPresence.Present;
        // An unexpected provider shape must never look like an empty value.
        using var ignored = JsonDocument.ParseValue(ref reader);
        return BlaaizTinPresence.Unknown;
    }

    public override void Write(Utf8JsonWriter writer, BlaaizTinPresence value, JsonSerializerOptions options)
    {
        // Diagnostic serialization is deliberately not a provider Tin value.
        // Reading it again remains Unknown and cannot grant creation permission.
        writer.WriteStartObject();
        writer.WriteString("presence", value.ToString());
        writer.WriteEndObject();
    }
}
