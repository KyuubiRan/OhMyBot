namespace OhMyBot.Core.Infrastructure.Messaging;

using OhMyBot.Contracts.Grpc;
using OhMyBot.Contracts.Events;

public interface INotificationPublisher
{
    /// <param name="menuTokens">
    /// 与 <paramref name="messages"/> 同序的 QQ 编号菜单 token；元素为空表示该条无菜单。
    /// 仅 QQ 平台有效，用于让主动推送的消息也能被回复序号选择。
    /// </param>
    Task PublishAsync(
        BotPlatform platform,
        string botInstanceId,
        string chatId,
        IReadOnlyList<string> messages,
        IReadOnlyList<string>? menuTokens = null,
        CancellationToken cancellationToken = default);

    Task PublishTelegramAsync(
        string botInstanceId,
        string chatId,
        IReadOnlyList<string> messages,
        CancellationToken cancellationToken = default);

    /// <summary>发布逐条保留行列的交互通知。旧实现默认发送其已有的文本/编号菜单。</summary>
    Task PublishInteractiveAsync(
        BotPlatform platform,
        string botInstanceId,
        string chatId,
        IReadOnlyList<string> messages,
        IReadOnlyList<BotNotificationKeyboard?>? keyboards,
        IReadOnlyList<string>? menuTokens = null,
        IReadOnlyList<string>? fallbackMessages = null,
        CancellationToken cancellationToken = default)
        => PublishAsync(platform, botInstanceId, chatId,
            (platform is BotPlatform.Qq or BotPlatform.QqOfficial) && fallbackMessages is not null ? fallbackMessages : messages,
            menuTokens, cancellationToken);
}
