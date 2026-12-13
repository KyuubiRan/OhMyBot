using System.Text.Json;
using OhMyBot.Contracts.Grpc;
using OhMyBot.QQBot;

namespace OhMyBot.QQOfficialGateway;

public sealed record QQOfficialInboundInteraction(QQBotInteraction Interaction, QQOfficialAddress Target,
    string ChatId, string UserId, BotChatType ChatType, string Payload, string MessageId, string EnvelopeEventId);

public static class QQOfficialInteraction
{
    public static bool TryRead(QQBotEvent evt, QQOfficialGatewayOptions options, out QQBotInteraction interaction)
    {
        interaction = null!;
        if (evt.Op != 0 || evt.Type != "INTERACTION_CREATE") return false;
        try { interaction = evt.DeserializeData<QQBotInteraction>()!; }
        catch (JsonException) { return false; }
        return interaction is { Type: 11 or 12 }
            && interaction.ApplicationId == options.AppId
            && !string.IsNullOrWhiteSpace(interaction.Id) && interaction.Id.Length <= 256
            && !interaction.Id.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
            && !interaction.Id.StartsWith("INTERACTION_CREATE:", StringComparison.Ordinal)
            && (interaction.Data?.Type is null || interaction.Data.Type == interaction.Type);
    }

    public static bool TryMap(QQBotEvent evt, QQOfficialGatewayOptions options,
        QQOfficialReferenceCache? references, out QQOfficialInboundInteraction incoming)
    {
        incoming = null!;
        if (!TryRead(evt, options, out var value) || string.IsNullOrEmpty(value.Data?.Resolved?.ButtonData)
            || string.IsNullOrWhiteSpace(evt.Id) || evt.Id.Length > 1024 || evt.Id.Any(char.IsControl)) return false;
        var scene = value.Scene ?? value.ChatType switch { 0 => "guild", 1 => "group", 2 => "c2c", _ => string.Empty };
        if (value.ChatType is { } type && type != (scene switch { "guild" => 0, "group" => 1, "c2c" => 2, _ => -1 })) return false;
        try
        {
            QQOfficialAddress target;
            string uid;
            switch (scene)
            {
                case "c2c":
                    target = new(QQOfficialTargetKind.User, value.UserOpenId ?? string.Empty);
                    uid = QQOfficialAddress.User(options.AppId, target.Id);
                    break;
                case "group":
                    target = new(QQOfficialTargetKind.Group, value.GroupOpenId ?? string.Empty);
                    uid = QQOfficialAddress.User(options.AppId, value.GroupMemberOpenId ?? string.Empty);
                    break;
                case "guild":
                    target = references?.ResolveInteractionTarget(value) ?? new(QQOfficialTargetKind.Channel, value.ChannelId ?? string.Empty);
                    uid = QQOfficialAddress.GuildUser(options.AppId, value.Data.Resolved.UserId ?? string.Empty);
                    break;
                default: return false;
            }
            incoming = new(value, target, target.ToScopedId(options.AppId), uid,
                target.Kind is QQOfficialTargetKind.User or QQOfficialTargetKind.DirectMessage ? BotChatType.Private : BotChatType.Group,
                value.Data.Resolved.ButtonData, value.Data.Resolved.MessageId ?? string.Empty, evt.Id);
            return true;
        }
        catch (ArgumentException) { return false; }
    }
}

/// <summary>接收后立即启动一次 PUT，不被 Core 重连或会话队列阻塞。结果不明也不重发。</summary>
public sealed class QQOfficialInteractionAcknowledger(IQQBotClient client, QQOfficialGatewayOptions options,
    TimeProvider timeProvider, ILogger<QQOfficialInteractionAcknowledger> logger)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (DateTimeOffset Expires, Task Task)> _acknowledged = new(StringComparer.Ordinal);

    public Task BeginAsync(QQBotEvent evt)
    {
        if (!QQOfficialInteraction.TryRead(evt, options, out var interaction)) return Task.CompletedTask;
        lock (_lock)
        {
            var now = timeProvider.GetUtcNow();
            if (_acknowledged.TryGetValue(interaction.Id, out var existing) && (existing.Expires > now || !existing.Task.IsCompleted)) return existing.Task;
            foreach (var expired in _acknowledged.Where(p => p.Value.Expires <= now && p.Value.Task.IsCompleted).Select(p => p.Key).ToArray())
                _acknowledged.Remove(expired);
            if (_acknowledged.Count >= options.MaxDeduplicationEntries)
            {
                logger.LogWarning("QQ official interaction acknowledgement cache is at capacity.");
                return Task.CompletedTask;
            }
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _acknowledged[interaction.Id] = (now + options.DeduplicationTtl, completion.Task);
            _ = SendAsync(interaction.Id, completion);
            return completion.Task;
        }
    }

    private async Task SendAsync(string id, TaskCompletionSource completion)
    {
        try { await client.AcknowledgeInteractionAsync(id, 0); }
        catch (Exception error) { QQOfficialErrorLogging.Warning(logger, "interaction acknowledgement", error); }
        finally { completion.TrySetResult(); }
    }
}
