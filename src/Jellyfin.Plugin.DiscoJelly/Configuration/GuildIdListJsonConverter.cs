using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.DiscoJelly.Configuration;

/// <summary>
/// Serializes <c>List&lt;ulong&gt;</c> guild IDs as JSON strings in both
/// directions. Discord snowflakes (~1.9e19) exceed
/// <c>Number.MAX_SAFE_INTEGER</c>, so a numeric round-trip through the
/// browser would silently corrupt IDs; strings are exact. Reads also accept
/// plain numbers for tolerance (M1.2, issue #18).
/// </summary>
public sealed class GuildIdListJsonConverter : JsonConverter<List<ulong>>
{
    /// <inheritdoc />
    public override List<ulong> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var result = new List<ulong>();
        if (reader.TokenType == JsonTokenType.Null)
        {
            return result;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Expected array of guild IDs.");
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    var text = reader.GetString();
                    if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                    {
                        throw new JsonException($"Invalid guild ID '{text}'.");
                    }

                    result.Add(parsed);
                    break;
                case JsonTokenType.Number:
                    result.Add(reader.GetUInt64());
                    break;
                default:
                    throw new JsonException("Expected guild ID string or number.");
            }
        }

        return result;
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, List<ulong> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var id in value)
        {
            writer.WriteStringValue(id.ToString(CultureInfo.InvariantCulture));
        }

        writer.WriteEndArray();
    }
}
