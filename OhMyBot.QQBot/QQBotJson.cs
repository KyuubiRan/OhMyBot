using System.Text.Json;
using System.Text.Json.Serialization;

namespace OhMyBot.QQBot;

public static class QQBotJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            MaxDepth = 64
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
