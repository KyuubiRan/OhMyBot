using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OhMyBot.QQBot;

public sealed class QQBotEvent
{
    public int Op { get; set; }
    public string? Id { get; set; }
    [JsonPropertyName("s")] public long? Sequence { get; set; }
    [JsonPropertyName("t")] public string? Type { get; set; }
    [JsonPropertyName("d")] public JsonElement Data { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalData { get; set; }

    public T? DeserializeData<T>() => Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
        ? default : Data.Deserialize<T>(QQBotJson.Options);

    public static QQBotEvent Parse(string json) => Parse(Encoding.UTF8.GetBytes(json));

    public static QQBotEvent Parse(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("op", out var op)
            || op.ValueKind != JsonValueKind.Number || !op.TryGetInt32(out _) || !root.TryGetProperty("d", out _))
            throw new JsonException("Invalid QQ event envelope.");
        var result = root.Deserialize<QQBotEvent>(QQBotJson.Options) ?? throw new JsonException("Invalid QQ event envelope.");
        if (result.Op == 0 && string.IsNullOrWhiteSpace(result.Type)) throw new JsonException("Dispatch event type is required.");
        return result;
    }
}
