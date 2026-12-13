using OhMyBot.QQBot;

namespace OhMyBot.QQOfficialGateway;

/// <summary>平台 ref_idx 与已发送 message id 的有界映射；绝不把 ref_idx 当作 message id 使用。</summary>
public sealed class QQOfficialReferenceCache(TimeProvider timeProvider)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<(string Chat, string Reference), (string Message, DateTimeOffset Expires)> _entries = [];
    private readonly Dictionary<(string Chat, string Message), (IReadOnlyList<QQBotAttachment> Attachments, DateTimeOffset Expires)> _attachments = [];
    private readonly Dictionary<string, (QQOfficialAddress Target, string? ChannelId, DateTimeOffset Expires)> _sentTargets = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Chat, string Message), (string UserId, string? ChannelId, DateTimeOffset Expires)> _authors = [];
    private readonly Dictionary<(string Chat, string Event), (string UserId, string? ChannelId, DateTimeOffset Expires)> _interactions = [];
    private readonly Dictionary<(string Guild, string Channel), (QQOfficialAddress Target, DateTimeOffset Expires)> _directConversations = [];
    private const int Capacity = 10_000;

    // 单聊、群聊的按钮事件可能没有 message_id。按 Core 生成的一次性按钮 payload
    // 找回本进程确实发送过的面板，不能用最近一条消息或事件携带的任意 ID 撤回。
    private sealed record Panel(string Chat, string User, string MessageId, string[] Buttons, DateTimeOffset Expires);
    private readonly Queue<Panel> _panels = new();
    private readonly Dictionary<(string Chat, string User, string Payload), Panel> _panelButtons = [];

    internal void RememberPanel(string chatId, string userId, QQBotMessage sent, QQBotKeyboard keyboard)
    {
        if (keyboard.Content is null || string.IsNullOrWhiteSpace(sent.Id)) return;
        var buttons = keyboard.Content.Rows.SelectMany(row => row.Buttons)
            .Select(button => button.Action?.Data).OfType<string>().Where(data => data.Length > 0).Distinct().ToArray();
        if (buttons.Length == 0) return;
        lock (_lock)
        {
            var now = timeProvider.GetUtcNow();
            var sentAt = sent.Timestamp is { } timestamp && timestamp < now ? timestamp : now;
            var panel = new Panel(chatId, userId, sent.Id, buttons, sentAt.AddMinutes(2));
            if (panel.Expires <= now) return;
            while (_panels.TryPeek(out var first) && (first.Expires <= now || _panels.Count >= Capacity))
                ForgetPanel(_panels.Dequeue());
            _panels.Enqueue(panel);
            foreach (var payload in buttons)
                _panelButtons[(chatId, userId, payload)] = panel;
        }
    }

    internal string? TakePanel(QQOfficialInboundInteraction click)
    {
        lock (_lock)
        {
            if (!_panelButtons.TryGetValue((click.ChatId, click.UserId, click.Payload), out var panel)
                || (!string.IsNullOrEmpty(click.MessageId) && click.MessageId != panel.MessageId))
                return null;
            // 同一面板的多个按钮并发完成时，至多有一个调用者能取得撤回资格。
            ForgetPanel(panel);
            return panel.Expires > timeProvider.GetUtcNow() ? panel.MessageId : null;
        }
    }

    private void ForgetPanel(Panel panel)
    {
        foreach (var payload in panel.Buttons)
        {
            var key = (panel.Chat, panel.User, payload);
            if (_panelButtons.TryGetValue(key, out var current) && ReferenceEquals(current, panel))
                _panelButtons.Remove(key);
        }
    }

    public static bool HasReference(QQBotIncomingMessage message)
        => !string.IsNullOrEmpty(message.MessageReference?.MessageId)
            || !string.IsNullOrEmpty(QQOfficialMessageScene.GetValue(message.MessageScene, "ref_msg_idx"))
            || (message.MessageType == 103 && message.MsgElements is { ValueKind: System.Text.Json.JsonValueKind.Array } elements
                && elements.GetArrayLength() > 0);

    public void Remember(string chatId, QQBotMessage sent, QQOfficialAddress? target = null, string? channelId = null)
    {
        if (string.IsNullOrEmpty(sent.Id)) return;
        lock (_lock)
        {
            if (target is not null)
            {
                if (channelId is null && sent.AdditionalData is { } extra && extra.TryGetValue("channel_id", out var channel)
                    && channel.ValueKind == System.Text.Json.JsonValueKind.String) channelId = channel.GetString();
                if (_sentTargets.Count >= Capacity) _sentTargets.Remove(_sentTargets.MinBy(p => p.Value.Expires).Key);
                _sentTargets[sent.Id] = (target, channelId, timeProvider.GetUtcNow() + TimeSpan.FromHours(1));
            }
            RememberReference(chatId, sent.ExtInfo?.RefIdx, sent.Id);
        }
    }

    public void RememberIncoming(QQOfficialInboundMessage incoming)
    {
        lock (_lock)
        {
            RememberReference(incoming.ChatId, QQOfficialMessageScene.GetValue(incoming.Message.MessageScene, "msg_idx"), incoming.Message.Id);
            if (_authors.Count >= Capacity) _authors.Remove(_authors.MinBy(p => p.Value.Expires).Key);
            _authors[(incoming.ChatId, incoming.Message.Id)] = (incoming.UserId, incoming.Message.ChannelId, timeProvider.GetUtcNow() + TimeSpan.FromHours(1));
            if (incoming.Target.Kind == QQOfficialTargetKind.DirectMessage && !string.IsNullOrEmpty(incoming.Message.ChannelId))
            {
                if (_directConversations.Count >= Capacity) _directConversations.Remove(_directConversations.MinBy(p => p.Value.Expires).Key);
                _directConversations[(incoming.Target.Id, incoming.Message.ChannelId)] = (incoming.Target, timeProvider.GetUtcNow() + TimeSpan.FromHours(1));
            }
            if (incoming.Message.Attachments is not { Count: > 0 } attachments) return;
            if (_attachments.Count >= Capacity) _attachments.Remove(_attachments.MinBy(p => p.Value.Expires).Key);
            _attachments[(incoming.ChatId, incoming.Message.Id)] = (attachments, timeProvider.GetUtcNow() + TimeSpan.FromHours(1));
        }
    }

    public void RememberInteraction(QQOfficialInboundInteraction incoming)
    {
        lock (_lock)
        {
            if (_interactions.Count >= Capacity) _interactions.Remove(_interactions.MinBy(p => p.Value.Expires).Key);
            _interactions[(incoming.ChatId, incoming.EnvelopeEventId)] = (incoming.UserId, incoming.Interaction.ChannelId,
                timeProvider.GetUtcNow() + TimeSpan.FromHours(1));
        }
    }

    public bool TryGetSourceContext(string chatId, string? sourceMessageId, string? sourceEventId, out string userId, out string? channelId)
    {
        userId = string.Empty;
        channelId = null;
        if (string.IsNullOrEmpty(sourceMessageId) == string.IsNullOrEmpty(sourceEventId)) return false;
        lock (_lock)
        {
            var isEvent = !string.IsNullOrEmpty(sourceEventId);
            var key = (chatId, isEvent ? sourceEventId! : sourceMessageId!);
            var entries = isEvent ? _interactions : _authors;
            if (!entries.TryGetValue(key, out var value)) return false;
            if (value.Expires <= timeProvider.GetUtcNow()) { entries.Remove(key); return false; }
            userId = value.UserId;
            channelId = value.ChannelId;
            return true;
        }
    }

    public string? ResolveAuthor(QQOfficialInboundMessage incoming)
    {
        if (incoming.AmbiguousMention) return null;
        if (!string.IsNullOrEmpty(incoming.ReplyToUserId)) return incoming.ReplyToUserId;
        if (Resolve(incoming) is not { } messageId) return null;
        lock (_lock)
        {
            var key = (incoming.ChatId, messageId);
            if (!_authors.TryGetValue(key, out var value)) return null;
            if (value.Expires > timeProvider.GetUtcNow()) return value.UserId;
            _authors.Remove(key);
            return null;
        }
    }

    public IReadOnlyList<QQBotAttachment>? ResolveAttachments(QQOfficialInboundMessage incoming)
    {
        if (incoming.Message.Attachments is { Count: > 0 } own) return own;
        if (Resolve(incoming) is not { } messageId) return null;
        lock (_lock)
        {
            var key = (incoming.ChatId, messageId);
            if (!_attachments.TryGetValue(key, out var value)) return null;
            if (value.Expires > timeProvider.GetUtcNow()) return value.Attachments;
            _attachments.Remove(key);
            return null;
        }
    }

    public QQOfficialAddress? ResolveInteractionTarget(QQBotInteraction interaction)
    {
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(interaction.Data?.Resolved?.MessageId)
                && _sentTargets.TryGetValue(interaction.Data.Resolved.MessageId, out var value))
            {
                if (value.Expires <= timeProvider.GetUtcNow()) _sentTargets.Remove(interaction.Data.Resolved.MessageId);
                else if (value.Target.Kind == QQOfficialTargetKind.DirectMessage && value.Target.Id == interaction.GuildId
                    && (value.ChannelId is null || value.ChannelId == interaction.ChannelId)) return value.Target;
            }
            if (!string.IsNullOrEmpty(interaction.GuildId) && !string.IsNullOrEmpty(interaction.ChannelId))
            {
                var key = (interaction.GuildId, interaction.ChannelId);
                if (_directConversations.TryGetValue(key, out var conversation))
                {
                    if (conversation.Expires > timeProvider.GetUtcNow()) return conversation.Target;
                    _directConversations.Remove(key);
                }
            }
            return null;
        }
    }

    private void RememberReference(string chatId, string? reference, string messageId)
    {
        if (string.IsNullOrEmpty(reference)) return;
        if (_entries.Count >= Capacity) _entries.Remove(_entries.MinBy(pair => pair.Value.Expires).Key);
        _entries[(chatId, reference)] = (messageId, timeProvider.GetUtcNow() + TimeSpan.FromHours(1));
    }

    public string? Resolve(QQOfficialInboundMessage incoming)
    {
        var direct = incoming.Message.MessageReference?.MessageId;
        var reference = direct ?? QQOfficialMessageScene.GetValue(incoming.Message.MessageScene, "ref_msg_idx");
        if (reference is null && incoming.Message.MessageType == 103
            && incoming.Message.MsgElements is { ValueKind: System.Text.Json.JsonValueKind.Array } elements)
        {
            var element = elements.EnumerateArray().FirstOrDefault();
            if (element.ValueKind == System.Text.Json.JsonValueKind.Object && element.TryGetProperty("msg_idx", out var index)
                && index.ValueKind == System.Text.Json.JsonValueKind.String) reference = index.GetString();
        }
        if (string.IsNullOrEmpty(reference)) return null;
        lock (_lock)
        {
            var key = (incoming.ChatId, reference);
            if (!_entries.TryGetValue(key, out var entry))
                return direct is not null && !direct.StartsWith("REFIDX_", StringComparison.Ordinal) ? direct : null;
            if (entry.Expires > timeProvider.GetUtcNow()) return entry.Message;
            _entries.Remove(key);
            return null;
        }
    }
}
