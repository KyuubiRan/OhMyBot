using System.Text.Json;
using System.Text.Json.Serialization;

namespace OhMyBot.QQBot;

/// <summary>INTERACTION_CREATE 的 d 事件体；Id 是互动自身 ID，不能使用外层带前缀的事件 ID。</summary>
public sealed class QQBotInteraction
{
    public string Id { get; set; } = string.Empty;
    public int Type { get; set; }
    public string? Scene { get; set; }
    public int? ChatType { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
    public string? GuildId { get; set; }
    public string? ChannelId { get; set; }
    [JsonPropertyName("user_openid")] public string? UserOpenId { get; set; }
    [JsonPropertyName("group_openid")] public string? GroupOpenId { get; set; }
    [JsonPropertyName("group_member_openid")] public string? GroupMemberOpenId { get; set; }
    public string? ApplicationId { get; set; }
    public int? Version { get; set; }
    public QQBotInteractionData? Data { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalData { get; set; }
}

public sealed class QQBotInteractionData
{
    public int? Type { get; set; }
    public QQBotInteractionResolved? Resolved { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalData { get; set; }
}

public sealed class QQBotInteractionResolved
{
    public string? ButtonData { get; set; }
    public string? ButtonId { get; set; }
    public string? UserId { get; set; }
    public string? FeatureId { get; set; }
    public string? MessageId { get; set; }
    public string? FeedbackOpt { get; set; }
    public int? Checked { get; set; }
    public string? Action { get; set; }
    public JsonElement? MessageScene { get; set; }
    public JsonElement? AuthorizeData { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalData { get; set; }
}
