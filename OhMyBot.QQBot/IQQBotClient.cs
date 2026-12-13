using System.Text.Json;

namespace OhMyBot.QQBot;

public interface IQQBotClient
{
    Task<QQBotUser> GetMeAsync(CancellationToken cancellationToken = default);
    Task<QQBotGatewayInfo> GetGatewayAsync(CancellationToken cancellationToken = default);
    Task<QQBotMessage> SendC2CMessageAsync(string userOpenId, QQBotMessageRequest request, CancellationToken cancellationToken = default);
    Task<QQBotMessage> SendGroupMessageAsync(string groupOpenId, QQBotMessageRequest request, CancellationToken cancellationToken = default);
    Task<QQBotMessage> SendChannelMessageAsync(string channelId, QQBotMessageRequest request, CancellationToken cancellationToken = default);
    Task<QQBotMessage> SendDirectMessageAsync(string guildId, QQBotMessageRequest request, CancellationToken cancellationToken = default);
    Task DeleteC2CMessageAsync(string userOpenId, string messageId, CancellationToken cancellationToken = default);
    Task DeleteGroupMessageAsync(string groupOpenId, string messageId, CancellationToken cancellationToken = default);
    Task DeleteChannelMessageAsync(string channelId, string messageId, bool hideTip = false, CancellationToken cancellationToken = default);
    Task DeleteDirectMessageAsync(string guildId, string messageId, bool hideTip = false, CancellationToken cancellationToken = default);
    Task<QQBotMediaUpload> UploadC2CMediaAsync(string userOpenId, QQBotMediaUploadRequest request, CancellationToken cancellationToken = default);
    Task<QQBotMediaUpload> UploadGroupMediaAsync(string groupOpenId, QQBotMediaUploadRequest request, CancellationToken cancellationToken = default);
    Task<QQBotDirectMessageSession> CreateDirectMessageAsync(string recipientId, string sourceGuildId, CancellationToken cancellationToken = default);
    Task AcknowledgeInteractionAsync(string interactionId, int code = 0, CancellationToken cancellationToken = default);
    Task<T> SendAsync<T>(HttpMethod method, string relativePath, object? body = null, CancellationToken cancellationToken = default);
}
