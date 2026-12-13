using System.Text.Json;
using OhMyBot.Contracts.Grpc;
using OhMyBot.QQBot;

namespace OhMyBot.QQOfficialGateway;

public sealed class QQOfficialBotIdentity
{
    private string _userId = string.Empty;
    public string UserId { get => Volatile.Read(ref _userId); set => Volatile.Write(ref _userId, value); }
}

public sealed record QQOfficialMention(string Id, string UserId, string? Nickname);

public sealed record QQOfficialInboundMessage(
    QQBotIncomingMessage Message,
    QQOfficialAddress Target,
    string ChatId,
    string UserId,
    BotChatType ChatType,
    string Text,
    string? ReplyToUserId = null)
{
    public QQOfficialMention? Mention { get; init; }
    public bool AmbiguousMention { get; init; }
}

public sealed class QQOfficialMessageMapper(QQOfficialGatewayOptions options, QQOfficialBotIdentity identity)
{
    public static bool IsMessageEvent(string? type) => type is "C2C_MESSAGE_CREATE" or "GROUP_AT_MESSAGE_CREATE"
        or "GROUP_MESSAGE_CREATE" or "AT_MESSAGE_CREATE" or "MESSAGE_CREATE" or "DIRECT_MESSAGE_CREATE";

    public bool TryMap(QQBotEvent evt, out QQOfficialInboundMessage incoming)
    {
        incoming = null!;
        if (evt.Op != 0 || !IsMessageEvent(evt.Type)) return false;
        var message = evt.DeserializeData<QQBotIncomingMessage>();
        if (message is null || string.IsNullOrEmpty(message.Id) || message.Author is not { } author
            || author.Bot || (!string.IsNullOrEmpty(identity.UserId) && author.Id == identity.UserId)) return false;

        QQOfficialAddress target;
        string uid;
        switch (evt.Type)
        {
            case "C2C_MESSAGE_CREATE":
                uid = First(author.UserOpenId, author.Id);
                target = new(QQOfficialTargetKind.User, uid);
                uid = QQOfficialAddress.User(options.AppId, uid);
                break;
            case "GROUP_AT_MESSAGE_CREATE":
            case "GROUP_MESSAGE_CREATE":
                if (string.IsNullOrEmpty(message.GroupOpenId)) return false;
                target = new(QQOfficialTargetKind.Group, message.GroupOpenId);
                uid = QQOfficialAddress.User(options.AppId, First(author.MemberOpenId, author.Id));
                break;
            case "AT_MESSAGE_CREATE":
            case "MESSAGE_CREATE":
                if (string.IsNullOrEmpty(message.ChannelId)) return false;
                target = new(QQOfficialTargetKind.Channel, message.ChannelId);
                uid = QQOfficialAddress.GuildUser(options.AppId, author.Id);
                break;
            case "DIRECT_MESSAGE_CREATE":
                if (string.IsNullOrEmpty(message.GuildId)) return false;
                target = new(QQOfficialTargetKind.DirectMessage, message.GuildId);
                uid = QQOfficialAddress.GuildUser(options.AppId, author.Id);
                break;
            default: return false;
        }

        var text = (message.Content ?? string.Empty).Trim();
        if (target.Kind is QQOfficialTargetKind.Channel && !string.IsNullOrEmpty(identity.UserId))
        {
            // 只移除机器人自身的协议 mention，不能把别人的 @ 或任意首段文字当作前缀删除。
            foreach (var prefix in new[] { $"<@!{identity.UserId}>", $"<@{identity.UserId}>" })
                if (text.StartsWith(prefix, StringComparison.Ordinal)) { text = text[prefix.Length..].TrimStart(); break; }
        }

        QQOfficialMention? mentioned = null;
        var ambiguous = false;
        foreach (var mention in message.Mentions ?? [])
        {
            if (mention.IsYou || (!string.IsNullOrEmpty(identity.UserId) && mention.Id == identity.UserId)) continue;
            var guild = target.Kind is QQOfficialTargetKind.Channel or QQOfficialTargetKind.DirectMessage;
            var raw = guild ? mention.Id : First(mention.MemberOpenId, mention.Id);
            if (mention.Bot || mention.Scope is not (null or "single") || raw is "" or "all"
                || target.Kind == QQOfficialTargetKind.User || mentioned is not null)
            {
                ambiguous = true;
                mentioned = null;
                break;
            }
            var userId = guild ? QQOfficialAddress.GuildUser(options.AppId, raw) : QQOfficialAddress.User(options.AppId, raw);
            mentioned = new(raw, userId, mention.MemberNickname ?? mention.Username);
        }

        incoming = new(message, target, target.ToScopedId(options.AppId), uid,
            target.Kind is QQOfficialTargetKind.User or QQOfficialTargetKind.DirectMessage ? BotChatType.Private : BotChatType.Group,
            text, mentioned?.UserId) { Mention = mentioned, AmbiguousMention = ambiguous };
        return true;
    }

    private static string First(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrEmpty(value)) ?? string.Empty;
}

public static class QQOfficialMessageScene
{
    public static string? GetValue(JsonElement? scene, string name)
    {
        if (scene is not { ValueKind: JsonValueKind.Object } value || !value.TryGetProperty("ext", out var ext)) return null;
        if (ext.ValueKind == JsonValueKind.Array)
        {
            var prefix = name + "=";
            foreach (var field in ext.EnumerateArray())
                if (field.ValueKind == JsonValueKind.String && field.GetString() is { } text && text.StartsWith(prefix, StringComparison.Ordinal))
                    return text[prefix.Length..];
        }
        else if (ext.ValueKind == JsonValueKind.Object && ext.TryGetProperty(name, out var field))
            return field.ValueKind == JsonValueKind.String ? field.GetString()
                : field.ValueKind == JsonValueKind.Number ? field.GetRawText() : null;
        return null;
    }
}
