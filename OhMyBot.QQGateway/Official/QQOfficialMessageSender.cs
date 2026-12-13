using System.Globalization;
using System.Text;
using OhMyBot.Contracts.Events;
using OhMyBot.Contracts.Grpc;
using OhMyBot.QQBot;

namespace OhMyBot.QQOfficialGateway;

public sealed class QQOfficialMessageSender(
    IQQBotClient client,
    QQOfficialCommandGateway gateway,
    QQOfficialReferenceCache references,
    QQOfficialReplyBudget replyBudget,
    QQOfficialGatewayOptions options,
    ILogger<QQOfficialMessageSender> logger,
    QQOfficialMediaTransfer? mediaTransfer = null)
{
    private readonly SemaphoreSlim _channelSendGate = new(1, 1);
    private long _lastChannelSend;
    private readonly Lock _progressLock = new();
    private readonly Dictionary<(string Chat, string Key), DateTimeOffset> _progress = [];
    private sealed record Planned(QQBotMessageRequest Request, string MenuToken, QqAttachment? Attachment = null);

    public Task SendResponseAsync(QQOfficialInboundMessage incoming, CommandResponse response, CancellationToken cancellationToken = default)
        => SendPassiveAsync(incoming.Target, incoming.ChatId, incoming.UserId, incoming.ChatType,
            incoming.Message.Id, null, incoming.Message.ChannelId, response, cancellationToken);

    public Task SendInteractionResponseAsync(QQOfficialInboundInteraction incoming, CommandResponse response, CancellationToken cancellationToken = default)
        => SendPassiveAsync(incoming.Target, incoming.ChatId, incoming.UserId, incoming.ChatType,
            null, incoming, incoming.Interaction.ChannelId, response, cancellationToken);

    private async Task SendPassiveAsync(QQOfficialAddress target, string chatId, string userId, BotChatType chatType,
        string? sourceMessageId, QQOfficialInboundInteraction? interaction, string? channelId, CommandResponse response, CancellationToken cancellationToken)
    {
        // 发送接口要求最外层事件 id；PUT ACK 才使用 d.id。旧菜单消息不是本次用户源消息。
        var eventId = interaction?.EnvelopeEventId;
        IEnumerable<QqMessage>? messages = response.Qq?.Messages;
        if (interaction is not null && response.Qq?.Messages.Count is null or 0 && !string.IsNullOrWhiteSpace(response.CallbackAnswerText))
            messages = [new QqMessage { Text = response.CallbackAnswerText }];
        if (messages is null) return;
        var limit = target.Kind switch { QQOfficialTargetKind.User => 4, QQOfficialTargetKind.Group => 5, _ => 20 };
        var plan = Prepare(target, messages);
        if (plan.Count > limit) plan = [Plain("回复内容超过当前会话的消息限制，请缩小查询范围后重试。")];
        if (plan.Count == 0) return;
        var budgetKey = eventId is null ? sourceMessageId! : "interaction\0" + eventId;
        if (!replyBudget.TryReserve(chatId, budgetKey, plan.Count, limit, out var sequence))
        {
            plan = [Plain("本条消息的剩余回复次数不足，请重新发送命令。")];
            if (!replyBudget.TryReserve(chatId, budgetKey, 1, limit, out sequence))
            {
                logger.LogWarning("QQ official source-message reply budget is exhausted or at capacity.");
                return;
            }
        }
        // 仅跟踪成功的原生交互面板。普通回复、通知、进度、附件和编号降级均不参与撤回。
        var track = options.RecallReplacedPanels && response.Code == 0
            && target.Kind is QQOfficialTargetKind.User or QQOfficialTargetKind.Group
            && target.ToScopedId(options.AppId) == chatId
            && plan.Any(item => item.Request.Keyboard is not null);
        List<(QQBotMessage Sent, QQBotKeyboard Keyboard)>? panels = track ? [] : null;
        foreach (var item in plan)
        {
            cancellationToken.ThrowIfCancellationRequested();
            item.Request.MessageId = sourceMessageId;
            item.Request.EventId = eventId;
            item.Request.MessageSequence = sequence++;
            var sent = await SendAsync(target, item, cancellationToken);
            references.Remember(chatId, sent, target, channelId);
            var bound = await BindAsync(chatId, userId, chatType, item, sent, cancellationToken);
            if (!bound || string.IsNullOrWhiteSpace(sent.Id)) panels = null;
            if (item.Request.Keyboard is { } keyboard) panels?.Add((sent, keyboard));
        }

        // 所有分片均已发送并完成菜单绑定，才允许移除本次点击的旧面板。
        if (panels is not { Count: > 0 }) return;
        var previousId = interaction is { Interaction.Type: 11 } ? references.TakePanel(interaction) : null;
        foreach (var (sent, keyboard) in panels)
            references.RememberPanel(chatId, userId, sent, keyboard);
        if (previousId is not null && panels.All(panel => panel.Sent.Id != previousId))
            await RecallPanelAsync(target, previousId, cancellationToken);
    }

    private async Task RecallPanelAsync(QQOfficialAddress target, string messageId, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            if (target.Kind == QQOfficialTargetKind.User)
                await client.DeleteC2CMessageAsync(target.Id, messageId, timeout.Token);
            else if (target.Kind == QQOfficialTargetKind.Group)
                await client.DeleteGroupMessageAsync(target.Id, messageId, timeout.Token);
            logger.LogDebug("QQ official replaced panel recalled.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            // 新面板已经可用。撤回失败不能触发重发或额外的聊天提示。
            QQOfficialErrorLogging.Warning(logger, "panel recall", error);
        }
    }

    public Task SendNotificationAsync(string scopedChatId, IReadOnlyList<string> messages, IReadOnlyList<string>? menuTokens,
        CancellationToken cancellationToken = default)
        => SendNotificationMessagesAsync(scopedChatId, messages.Select((text, index) => new QqMessage
        {
            Text = text, MenuToken = menuTokens is { } tokens && index < tokens.Count ? tokens[index] ?? string.Empty : string.Empty
        }), cancellationToken);

    public Task SendNotificationAsync(BotNotificationEvent notification, CancellationToken cancellationToken = default)
    {
        if (!QQOfficialAddress.TryParse(notification.ChatId, options.AppId, out _))
            throw new ArgumentException("Notification target does not belong to this QQ official app.");
        var messages = notification.Messages.Select((text, index) =>
        {
            var message = new QqMessage
            {
                Text = text,
                MenuToken = notification.MenuTokens is { } tokens && index < tokens.Count ? tokens[index] ?? string.Empty : string.Empty,
                FallbackText = notification.FallbackMessages is { } fallback && index < fallback.Count ? fallback[index] ?? string.Empty : string.Empty
            };
            if (notification.Keyboards is { } keyboards && index < keyboards.Count && keyboards[index] is { } keyboard)
                foreach (var row in keyboard.Rows)
                    message.ButtonRows.Add(new ResponseButtonRow
                    {
                        Buttons = { row.Buttons.Select(button => new ResponseButton { Text = button.Text, Payload = button.Payload }) }
                    });
            return message;
        });
        return notification.MessageKey?.StartsWith("command-progress:", StringComparison.Ordinal) == true
            ? SendProgressAsync(notification, messages, cancellationToken)
            : SendNotificationMessagesAsync(notification.ChatId, messages, cancellationToken);
    }

    private async Task SendProgressAsync(BotNotificationEvent notification, IEnumerable<QqMessage> messages, CancellationToken cancellationToken)
    {
        if (!QQOfficialAddress.TryParse(notification.ChatId, options.AppId, out var target)
            || !references.TryGetSourceContext(notification.ChatId, notification.SourceMessageId, notification.SourceEventId, out var userId, out var channelId))
        {
            logger.LogWarning("QQ official progress notification has no admitted source context.");
            return;
        }
        var eventId = string.IsNullOrEmpty(notification.SourceEventId) ? null : notification.SourceEventId;
        var messageId = string.IsNullOrEmpty(notification.SourceMessageId) ? null : notification.SourceMessageId;
        var budgetKey = eventId is null ? messageId! : "interaction\0" + eventId;
        lock (_progressLock)
        {
            var now = DateTimeOffset.UtcNow;
            var key = (notification.ChatId, budgetKey);
            if (_progress.TryGetValue(key, out var expiry) && expiry > now) return;
            foreach (var expired in _progress.Where(p => p.Value <= now).Select(p => p.Key).ToArray()) _progress.Remove(expired);
            if (_progress.Count >= 10_000) return;
            _progress[key] = now + TimeSpan.FromHours(2);
        }
        var plan = Prepare(target, messages);
        if (plan.Count != 1) return;
        var limit = target.Kind switch { QQOfficialTargetKind.User => 4, QQOfficialTargetKind.Group => 5, _ => 20 };
        if (!replyBudget.TryReserve(notification.ChatId, budgetKey, 1, limit, out var sequence, reserveForLater: 2)) return;
        var item = plan[0];
        item.Request.MessageId = messageId;
        item.Request.EventId = eventId;
        item.Request.MessageSequence = sequence;
        var sent = await SendAsync(target, item, cancellationToken);
        references.Remember(notification.ChatId, sent, target, channelId);
        var type = target.Kind is QQOfficialTargetKind.User or QQOfficialTargetKind.DirectMessage ? BotChatType.Private : BotChatType.Group;
        await BindAsync(notification.ChatId, userId, type, item, sent, cancellationToken);
    }

    private async Task SendNotificationMessagesAsync(string scopedChatId, IEnumerable<QqMessage> messages, CancellationToken cancellationToken)
    {
        if (!QQOfficialAddress.TryParse(scopedChatId, options.AppId, out var target))
            throw new ArgumentException("Notification target does not belong to this QQ official app.");
        foreach (var item in Prepare(target, messages))
        {
            // 主动消息不借用旧 msg_id/event_id，是否可发送由开放平台授权与频控决定。
            var sent = await SendAsync(target, item, cancellationToken);
            references.Remember(scopedChatId, sent, target);
            var type = target.Kind is QQOfficialTargetKind.User or QQOfficialTargetKind.DirectMessage ? BotChatType.Private : BotChatType.Group;
            await BindAsync(scopedChatId, target.Kind == QQOfficialTargetKind.User ? scopedChatId : string.Empty, type, item, sent, cancellationToken);
        }
    }

    private async Task<bool> BindAsync(string chatId, string userId, BotChatType chatType, Planned item, QQBotMessage sent, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(item.MenuToken)) return true;
        if (string.IsNullOrWhiteSpace(sent.Id)) return false;
        var bound = await gateway.BindMenuAsync(chatId, sent.Id, userId, chatType, item.MenuToken, cancellationToken);
        if (!bound.Bound) logger.LogWarning("QQ official menu binding was not accepted by Core.");
        return bound.Bound;
    }

    private async Task<QQBotMessage> SendAsync(QQOfficialAddress target, Planned item, CancellationToken cancellationToken)
    {
        async Task<QQBotMessage> SendCoreAsync()
        {
            if (item.Attachment is { } attachment)
            {
                if (mediaTransfer is null) throw new InvalidOperationException("QQ official media transfer is unavailable.");
                return await mediaTransfer.SendAsync(target.Kind.ToString(), target.Id, item.Request, attachment, cancellationToken);
            }
            return await (target.Kind switch
            {
                QQOfficialTargetKind.User => client.SendC2CMessageAsync(target.Id, item.Request, cancellationToken),
                QQOfficialTargetKind.Group => client.SendGroupMessageAsync(target.Id, item.Request, cancellationToken),
                QQOfficialTargetKind.Channel => client.SendChannelMessageAsync(target.Id, item.Request, cancellationToken),
                QQOfficialTargetKind.DirectMessage => client.SendDirectMessageAsync(target.Id, item.Request, cancellationToken),
                _ => throw new ArgumentOutOfRangeException(nameof(target))
            });
        }
        if (target.Kind != QQOfficialTargetKind.Channel) return await SendCoreAsync();
        await _channelSendGate.WaitAsync(cancellationToken);
        try
        {
            var delay = TimeSpan.FromMilliseconds(250) - System.Diagnostics.Stopwatch.GetElapsedTime(_lastChannelSend);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken);
            _lastChannelSend = System.Diagnostics.Stopwatch.GetTimestamp();
            return await SendCoreAsync();
        }
        finally { _channelSendGate.Release(); }
    }

    private List<Planned> Plan(IEnumerable<QqMessage> input)
    {
        var result = new List<Planned>();
        foreach (var message in input)
        {
            var native = options.KeyboardMode == QQOfficialKeyboardMode.Native && message.ButtonRows.Count > 0;
            var text = options.KeyboardMode == QQOfficialKeyboardMode.Numbered && !string.IsNullOrEmpty(message.FallbackText)
                ? message.FallbackText : message.Text;
            var chunks = Split(text).ToList();
            if (chunks.Count == 0 && message.Attachment is null && !native) continue;
            if (chunks.Count == 0) chunks.Add(string.Empty);
            for (var i = 0; i < chunks.Count - 1; i++) result.Add(Plain(chunks[i]));
            if (message.Attachment is not null)
            {
                result.Add(new(new QQBotMessageRequest { Content = chunks[^1], MessageType = 0 }, native ? string.Empty : message.MenuToken, message.Attachment));
                if (!native) continue;
            }
            if (native)
            {
                var keyboard = Keyboard(message.ButtonRows);
                result.Add(new(new QQBotMessageRequest
                {
                    MessageType = 2, Markdown = new() { Content = MarkdownText(message.Attachment is null ? chunks[^1] : string.Empty) },
                    Keyboard = keyboard
                }, message.MenuToken));
            }
            else result.Add(Plain(chunks[^1], message.MenuToken));
        }
        return result;
    }

    private List<Planned> Prepare(QQOfficialAddress target, IEnumerable<QqMessage> messages)
    {
        var plan = Plan(messages);
        for (var index = 0; index < plan.Count; index++)
        {
            if (plan[index].Attachment is not { } attachment) continue;
            if (mediaTransfer is null)
            {
                plan[index] = Plain("QQ 官方媒体传输未配置，请联系 bot owner。", plan[index].MenuToken);
                continue;
            }
            try { mediaTransfer.ValidateAttachment(target.Kind.ToString(), attachment); }
            catch (QQOfficialMediaException error) { plan[index] = Plain(error.UserMessage, plan[index].MenuToken); }
        }
        return plan;
    }

    private static Planned Plain(string text, string token = "") => new(new QQBotMessageRequest { Content = text, MessageType = 0 }, token);

    private static QQBotKeyboard Keyboard(IReadOnlyList<ResponseButtonRow> rows)
    {
        if (rows.Count > 5 || rows.Any(row => row.Buttons.Count > 5))
            throw new InvalidOperationException("Core returned a QQ official keyboard larger than 5 by 5.");
        var id = 0;
        return new()
        {
            Content = new()
            {
                Rows = rows.Select(row => new QQBotKeyboardRow
                {
                    Buttons = row.Buttons.Select(button =>
                    {
                        var label = Label(button.Text);
                        return new QQBotButton
                        {
                            Id = (++id).ToString(CultureInfo.InvariantCulture),
                            RenderData = new() { Label = label, VisitedLabel = label, Style = 0 },
                            Action = new() { Type = 1, Data = button.Payload, Permission = new() { Type = 2 }, UnsupportTips = "当前客户端不支持此按钮，请更新 QQ。" }
                        };
                    }).ToArray()
                }).ToArray()
            }
        };
    }

    private static string Label(string value)
    {
        if (value.EnumerateRunes().Count() <= 10) return value;
        var elements = StringInfo.GetTextElementEnumerator(value);
        var text = new StringBuilder();
        var count = 0;
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            var length = element.EnumerateRunes().Count();
            if (count + length > 9) break;
            text.Append(element);
            count += length;
        }
        return text.Append('…').ToString();
    }

    private static string MarkdownText(string text)
    {
        if (string.IsNullOrEmpty(text)) return "\u200b";
        // Core 已输出纯文本。QQ 会显示方括号前的反斜杠，保留 [标题]、[开] 等标签，
        // 遇到链接或图片时只转义 ]( 中的左圆括号，避免把动态文本变成可点击内容。
        var result = new StringBuilder(text.Length);
        var lineStart = true;
        var leadingDigits = false;
        for (var index = 0; index < text.Length; index++)
        {
            var value = text[index];
            var escape = value switch
            {
                '\\' or '`' or '*' or '_' or '~' or '<' or '>' or '&' => true,
                '#' or '+' or '-' => lineStart,
                '.' => leadingDigits,
                '(' => index > 0 && text[index - 1] == ']',
                _ => false
            };
            if (escape) result.Append('\\');
            result.Append(value);
            leadingDigits = (lineStart || leadingDigits) && char.IsAsciiDigit(value);
            lineStart = value is '\r' or '\n' || (lineStart && char.IsWhiteSpace(value));
        }
        return result.ToString();
    }

    private IEnumerable<string> Split(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        var remaining = text;
        while (remaining.Length > options.MessageChunkSize)
        {
            var length = options.MessageChunkSize;
            if (char.IsHighSurrogate(remaining[length - 1])) length--;
            var newline = remaining.LastIndexOf('\n', length - 1, length);
            if (newline > length / 2) length = newline + 1;
            yield return remaining[..length];
            remaining = remaining[length..];
        }
        yield return remaining;
    }
}
