using OhMyBot.Contracts.Grpc;

namespace OhMyBot.Contracts.Events;

public sealed record BotNotificationEvent(
    string Type,
    BotPlatform Platform,
    string BotInstanceId,
    string ChatId,
    IReadOnlyList<string> Messages,
    DateTimeOffset CreatedAt)
{
    public const string TelegramEventType = "notification.telegram";
    public const string QqEventType = "notification.qq";
    public const string QqOfficialEventType = "notification.qq-official";
    public const string EventType = TelegramEventType;

    /// <summary>
    /// 与 <see cref="Messages"/> 同序的 QQ 编号菜单 token（<c>QqMessage.menu_token</c>）；
    /// 元素为空表示该条消息没有菜单。QQ 网关发出消息后据此调 BindQqMenu 绑定选项，
    /// 让主动推送的通知也能被回复序号选择。其它平台忽略本字段。
    /// </summary>
    public IReadOnlyList<string>? MenuTokens { get; init; }

    /// <summary>与 Messages 同序的原生键盘；null 元素表示该条消息没有键盘，保留原始行列。</summary>
    public IReadOnlyList<BotNotificationKeyboard?>? Keyboards { get; init; }

    /// <summary>与 Messages 同序的完整编号菜单，供原生键盘不可用时使用。</summary>
    public IReadOnlyList<string>? FallbackMessages { get; init; }

    /// <summary>
    /// 进度消息的逻辑键。Telegram 首次收到时发送并记录消息 ID，后续同键事件编辑原消息；
    /// OneBot QQ 照常追加；官方 QQ 按此键节流，避免占满被动消息额度。
    /// </summary>
    public string? MessageKey { get; init; }

    /// <summary>
    /// 已知的 Telegram 消息 ID，供按钮回调直接编辑原面板。其它平台忽略此字段。
    /// </summary>
    public string? EditMessageId { get; init; }

    /// <summary>被动回复进度对应的原用户消息；与 SourceEventId 互斥，不得猜测会话最近消息。</summary>
    public string? SourceMessageId { get; init; }

    /// <summary>官方 QQ 按钮互动的事件 ID；不能用机器人旧菜单消息 ID 代替。</summary>
    public string? SourceEventId { get; init; }

    public static string GetEventType(BotPlatform platform)
    {
        return platform switch
        {
            BotPlatform.Telegram => TelegramEventType,
            BotPlatform.Qq => QqEventType,
            BotPlatform.QqOfficial => QqOfficialEventType,
            _ => throw new ArgumentOutOfRangeException(nameof(platform), platform, "Unsupported notification platform.")
        };
    }

    public static BotNotificationEvent Create(
        BotPlatform platform,
        string botInstanceId,
        string chatId,
        IReadOnlyList<string> messages,
        DateTimeOffset createdAt,
        IReadOnlyList<string>? menuTokens = null,
        IReadOnlyList<BotNotificationKeyboard?>? keyboards = null,
        IReadOnlyList<string>? fallbackMessages = null)
    {
        return new BotNotificationEvent(GetEventType(platform), platform, botInstanceId, chatId, messages, createdAt)
        {
            MenuTokens = menuTokens,
            Keyboards = keyboards,
            FallbackMessages = fallbackMessages
        };
    }

    public static BotNotificationEvent Telegram(
        string botInstanceId,
        string chatId,
        IReadOnlyList<string> messages,
        DateTimeOffset createdAt)
    {
        return Create(BotPlatform.Telegram, botInstanceId, chatId, messages, createdAt);
    }

    public static BotNotificationEvent Progress(
        BotPlatform platform,
        string botInstanceId,
        string chatId,
        string message,
        string messageKey,
        string? editMessageId,
        DateTimeOffset createdAt,
        string? sourceMessageId = null,
        string? sourceEventId = null)
    {
        if (!string.IsNullOrEmpty(sourceMessageId) && !string.IsNullOrEmpty(sourceEventId))
            throw new ArgumentException("Only one passive reply context may be supplied.");
        return Create(platform, botInstanceId, chatId, [message], createdAt) with
        {
            MessageKey = messageKey,
            EditMessageId = editMessageId,
            SourceMessageId = sourceMessageId,
            SourceEventId = sourceEventId
        };
    }
}

public sealed record BotNotificationKeyboard(IReadOnlyList<BotNotificationButtonRow> Rows);
public sealed record BotNotificationButtonRow(IReadOnlyList<BotNotificationButton> Buttons);
public sealed record BotNotificationButton(string Text, string Payload);
