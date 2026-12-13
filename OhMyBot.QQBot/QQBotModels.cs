using System.Text.Json;
using System.Text.Json.Serialization;

namespace OhMyBot.QQBot;

public class QQBotUser
{
    public string Id { get; set; } = string.Empty;
    [JsonPropertyName("user_openid")] public string? UserOpenId { get; set; }
    [JsonPropertyName("member_openid")] public string? MemberOpenId { get; set; }
    public string? MemberNickname { get; set; }
    public bool IsYou { get; set; }
    public string? Scope { get; set; }
    public string? Username { get; set; }
    public string? Avatar { get; set; }
    public bool Bot { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalData { get; set; }
}

public class QQBotMessageRequest
{
    public string? Content { get; set; }
    [JsonPropertyName("msg_type")] public int MessageType { get; set; }
    [JsonPropertyName("msg_id")] public string? MessageId { get; set; }
    public string? EventId { get; set; }
    [JsonPropertyName("msg_seq")] public int? MessageSequence { get; set; }
    public QQBotMarkdown? Markdown { get; set; }
    public QQBotKeyboard? Keyboard { get; set; }
    public QQBotMediaInfo? Media { get; set; }
    public QQBotMessageReference? MessageReference { get; set; }
    public bool? IsWakeup { get; set; }
    public QQBotInputNotify? InputNotify { get; set; }
    public string? Image { get; set; }
    public JsonElement? Embed { get; set; }
    public JsonElement? Ark { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalData { get; set; }
}

public class QQBotMessage
{
    public string Id { get; set; } = string.Empty;
    public DateTimeOffset? Timestamp { get; set; }
    public string? Content { get; set; }
    public QQBotMessageExtInfo? ExtInfo { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalData { get; set; }
}

public sealed class QQBotMessageExtInfo
{
    public string? RefIdx { get; set; }
}

public sealed class QQBotIncomingMessage : QQBotMessage
{
    public QQBotUser? Author { get; set; }
    [JsonPropertyName("group_openid")] public string? GroupOpenId { get; set; }
    public string? GuildId { get; set; }
    public string? ChannelId { get; set; }
    public int? MessageType { get; set; }
    public JsonElement? MessageScene { get; set; }
    public QQBotMessageReference? MessageReference { get; set; }
    public IReadOnlyList<QQBotAttachment>? Attachments { get; set; }
    public IReadOnlyList<QQBotUser>? Mentions { get; set; }
    public JsonElement? MsgElements { get; set; }
    public JsonElement? ArkData { get; set; }
}

public sealed class QQBotAttachment
{
    public string? Id { get; set; }
    public string? Filename { get; set; }
    public string? Url { get; set; }
    public string? ContentType { get; set; }
    public long? Size { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalData { get; set; }
}

public sealed class QQBotMessageReference
{
    public string? MessageId { get; set; }
    public bool? IgnoreGetMessageError { get; set; }
}

public sealed class QQBotMarkdown
{
    public string? Content { get; set; }
    public bool? ForceVerifyImageResource { get; set; }
}

public sealed class QQBotMediaInfo
{
    public string FileInfo { get; set; } = string.Empty;
}

public sealed class QQBotInputNotify
{
    public int InputType { get; set; } = 1;
    public int InputSecond { get; set; } = 60;
}

public sealed class QQBotKeyboard
{
    public string? Id { get; set; }
    public QQBotKeyboardContent? Content { get; set; }
}

public sealed class QQBotKeyboardContent
{
    public IReadOnlyList<QQBotKeyboardRow> Rows { get; set; } = [];
}

public sealed class QQBotKeyboardRow
{
    public IReadOnlyList<QQBotButton> Buttons { get; set; } = [];
}

public sealed class QQBotButton
{
    public string? Id { get; set; }
    public QQBotButtonRenderData? RenderData { get; set; }
    public QQBotButtonAction? Action { get; set; }
    public string? GroupId { get; set; }
}

public sealed class QQBotButtonRenderData
{
    public string? Label { get; set; }
    public string? VisitedLabel { get; set; }
    public int Style { get; set; }
}

public sealed class QQBotButtonAction
{
    public int Type { get; set; }
    public QQBotButtonPermission? Permission { get; set; }
    public string? Data { get; set; }
    public string? UnsupportTips { get; set; }
    public bool? Enter { get; set; }
    public bool? Reply { get; set; }
    public int? Anchor { get; set; }
    public QQBotButtonModal? Modal { get; set; }
}

public sealed class QQBotButtonPermission
{
    public int Type { get; set; } = 2;
    public IReadOnlyList<string>? SpecifyUserIds { get; set; }
    public IReadOnlyList<string>? SpecifyRoleIds { get; set; }
}

public sealed class QQBotButtonModal
{
    public string? Content { get; set; }
    public string? ConfirmText { get; set; }
    public string? CancelText { get; set; }
}

public sealed class QQBotMediaUploadRequest
{
    public int FileType { get; set; }
    public string? Url { get; set; }
    public bool SrvSendMsg { get; set; }
    public string? UploadId { get; set; }
    public string? FileName { get; set; }
    public string? FileData { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalData { get; set; }
}

public sealed class QQBotMediaUpload
{
    public string? FileUuid { get; set; }
    public string FileInfo { get; set; } = string.Empty;
    public int? Ttl { get; set; }
    public string? Id { get; set; }
    public string? RawUrl { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalData { get; set; }
}

public sealed class QQBotDirectMessageSession
{
    public string GuildId { get; set; } = string.Empty;
    public string ChannelId { get; set; } = string.Empty;
    public string? CreateTime { get; set; }
}

public sealed class QQBotGuild
{
    public string Id { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? OwnerId { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalData { get; set; }
}

public sealed class QQBotChannel
{
    public string Id { get; set; } = string.Empty;
    public string? GuildId { get; set; }
    public string? Name { get; set; }
    public int? Type { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalData { get; set; }
}

public sealed class QQBotGatewayInfo
{
    public string Url { get; set; } = string.Empty;
    public int? Shards { get; set; }
    public JsonElement? SessionStartLimit { get; set; }
}

public sealed class QQBotUploadPrepareRequest
{
    public int FileType { get; set; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] public long FileSize { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string Md5 { get; set; } = string.Empty;
    public string Sha1 { get; set; } = string.Empty;
    [JsonPropertyName("md5_10m")] public string Md5First10M { get; set; } = string.Empty;
}

public sealed class QQBotUploadPrepare
{
    public string UploadId { get; set; } = string.Empty;
    public long BlockSize { get; set; }
    public IReadOnlyList<QQBotUploadPart> Parts { get; set; } = [];
    public QQBotUploadConfig? UploadConfig { get; set; }
}

public sealed class QQBotUploadPart
{
    public int Index { get; set; }
    public string PresignedUrl { get; set; } = string.Empty;
    public long BlockSize { get; set; }
}

public sealed class QQBotUploadConfig
{
    public int Concurrency { get; set; }
    public int RetryTimeout { get; set; }
    public int RetryDelay { get; set; }
}

public sealed class QQBotUploadPartFinishRequest
{
    public string UploadId { get; set; } = string.Empty;
    public int PartIndex { get; set; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] public long BlockSize { get; set; }
    public string Md5 { get; set; } = string.Empty;
}
