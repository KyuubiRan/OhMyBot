using System.Text;
using OhMyBot.Contracts.Grpc;
using OhMyBot.Contracts.Events;
using OhMyBot.Core.Commanding.Presentation;

namespace OhMyBot.Core.Commanding.Qq;

/// <summary>
/// 把「Telegram 形态」的交互响应（文本 + button_rows）在 gRPC 边界渲染成 QQ 编号菜单纯文本。
/// 每个按钮 → 一个编号项，编号 N 对应第 N 个按钮的 payload（回调 token）。选项 payload 存入
/// <see cref="QqMenuStore"/> 得到 menu_token 写进 QqMessage，供网关发出后 BindQqMenu 绑定到消息 id。
/// </summary>
public sealed class QqMenuConverter(QqMenuStore menuStore)
{
    /// <summary>
    /// 官方 QQ 保留面板的全部按钮行列及附件；同时生成完整编号菜单以供配置降级。
    /// 原始行顺序拆分为最多 5 行、每行最多 5 个按钮；每块编号菜单独立绑定。
    /// </summary>
    public async Task<CommandResponse> ToOfficialQqAsync(
        CommandResponse response,
        BotChatType chatType,
        CancellationToken cancellationToken = default)
    {
        if (response.PlatformResponseCase != CommandResponse.PlatformResponseOneofCase.Telegram)
            return response;

        var qq = new QqResponse();
        foreach (var message in response.Telegram.Messages)
        {
            var text = message.ParseMode switch
            {
                TelegramParseMode.MarkdownV2 => MarkdownV2.ToPlain(message.Text),
                TelegramParseMode.Html => System.Net.WebUtility.HtmlDecode(
                    System.Text.RegularExpressions.Regex.Replace(message.Text, "<[^>]*>", string.Empty,
                        System.Text.RegularExpressions.RegexOptions.NonBacktracking)),
                _ => message.Text
            };
            var buttons = message.ButtonRows.SelectMany(row => row.Buttons)
                .Where(button => !string.IsNullOrEmpty(button.Payload)).ToArray();
            var attachment = message.Document is { } document
                ? new QqAttachment { FileName = document.FileName, ContentType = document.ContentType, Content = document.Content }
                : message.Sticker is { } sticker
                    ? new QqAttachment { FileName = sticker.FileName, ContentType = sticker.ContentType, Content = sticker.Content, IsSticker = true }
                    : null;
            if (string.IsNullOrWhiteSpace(text) && buttons.Length == 0 && attachment is null) continue;

            var rows = message.ButtonRows.SelectMany(row => row.Buttons.Chunk(5).Select(slice =>
            {
                var result = new ResponseButtonRow();
                result.Buttons.AddRange(slice.Select(button => button.Clone()));
                return result;
            })).ToArray();
            ResponseButtonRow[][] blocks = rows.Length == 0 ? [Array.Empty<ResponseButtonRow>()] : rows.Chunk(5).ToArray();
            for (var block = 0; block < blocks.Length; block++)
            {
                var blockText = block == 0 ? text : $"更多选项（{block + 1}/{blocks.Length}）";
                var choices = blocks[block].SelectMany(row => row.Buttons).Where(button => !string.IsNullOrEmpty(button.Payload)).ToArray();
                var converted = new QqMessage
                {
                    Text = blockText,
                    FallbackText = choices.Length == 0 ? blockText : RenderMenu(blockText, choices.Select(button => button.Text).ToArray(), chatType),
                    MenuToken = choices.Length == 0 ? string.Empty
                        : await menuStore.PutTokenAsync(choices.Select(button => button.Payload).ToArray(), cancellationToken: cancellationToken),
                    Attachment = block == 0 ? attachment : null
                };
                converted.ButtonRows.AddRange(blocks[block]);
                qq.Messages.Add(converted);
            }
        }

        response.Qq = qq;
        // 官方 interaction ACK 只有 code，没有 toast 文本字段；成功提示并入正文。
        if (response.Code == 0 && !string.IsNullOrWhiteSpace(response.CallbackAnswerText) && qq.Messages.Count > 0)
        {
            var first = qq.Messages[0];
            first.Text = Prefix(response.CallbackAnswerText, first.Text);
            first.FallbackText = Prefix(response.CallbackAnswerText, first.FallbackText);
        }
        return response;
    }

    /// <summary>富通知与命令使用相同的官方键盘尺寸及编号索引规则，保留每条通知自己的键盘。</summary>
    public async Task<BotNotificationEvent> ToOfficialNotificationAsync(BotNotificationEvent notification,
        CancellationToken cancellationToken = default)
    {
        if (notification.Platform != BotPlatform.QqOfficial || notification.Keyboards is null
            || !notification.Keyboards.Any(keyboard => keyboard is not null
                && (keyboard.Rows.Count > 5 || keyboard.Rows.Any(row => row.Buttons.Count > 5)))) return notification;
        var messages = new List<string>();
        var keyboards = new List<BotNotificationKeyboard?>();
        var tokens = new List<string>();
        var fallbacks = new List<string>();
        for (var index = 0; index < notification.Messages.Count; index++)
        {
            var keyboard = index < notification.Keyboards.Count ? notification.Keyboards[index] : null;
            if (keyboard is null || (keyboard.Rows.Count <= 5 && keyboard.Rows.All(row => row.Buttons.Count <= 5)))
            {
                messages.Add(notification.Messages[index]);
                keyboards.Add(keyboard);
                tokens.Add(notification.MenuTokens is { } originalTokens && index < originalTokens.Count ? originalTokens[index] : string.Empty);
                fallbacks.Add(notification.FallbackMessages is { } originalFallback && index < originalFallback.Count
                    ? originalFallback[index] : notification.Messages[index]);
                continue;
            }
            var message = new TelegramMessage { Text = notification.Messages[index], ParseMode = TelegramParseMode.None };
            foreach (var row in keyboard.Rows)
                message.ButtonRows.Add(new ResponseButtonRow
                    { Buttons = { row.Buttons.Select(button => new ResponseButton { Text = button.Text, Payload = button.Payload }) } });
            var converted = await ToOfficialQqAsync(new CommandResponse
                { Telegram = new TelegramResponse { Messages = { message } } }, BotChatType.Private, cancellationToken);
            foreach (var part in converted.Qq.Messages)
            {
                messages.Add(part.Text);
                keyboards.Add(new(part.ButtonRows.Select(row => new BotNotificationButtonRow(
                    row.Buttons.Select(button => new BotNotificationButton(button.Text, button.Payload)).ToArray())).ToArray()));
                tokens.Add(part.MenuToken);
                fallbacks.Add(part.FallbackText);
            }
        }
        return notification with { Messages = messages, Keyboards = keyboards, MenuTokens = tokens, FallbackMessages = fallbacks };
    }

    private static string Prefix(string notice, string text)
        => string.IsNullOrEmpty(text) ? notice : $"{notice}\n\n{text}";

    /// <summary>
    /// 若 <paramref name="response"/> 带 Telegram 分支则转换为 QQ 分支（含编号菜单）；否则原样返回。
    /// </summary>
    public async Task<CommandResponse> ToQqAsync(
        CommandResponse response,
        BotChatType chatType,
        CancellationToken cancellationToken = default)
    {
        if (response.PlatformResponseCase != CommandResponse.PlatformResponseOneofCase.Telegram)
        {
            return response;
        }

        var qq = new QqResponse();
        foreach (var message in response.Telegram.Messages)
        {
            var text = MarkdownV2.ToPlain(message.Text);
            var payloads = message.ButtonRows
                .SelectMany(row => row.Buttons)
                .Select(button => button.Payload)
                .Where(payload => !string.IsNullOrEmpty(payload))
                .ToArray();
            var labels = message.ButtonRows
                .SelectMany(row => row.Buttons)
                .Where(button => !string.IsNullOrEmpty(button.Payload))
                .Select(button => button.Text)
                .ToArray();

            if (payloads.Length == 0)
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    qq.Messages.Add(new QqMessage { Text = text });
                }

                continue;
            }

            var token = await menuStore.PutTokenAsync(payloads, cancellationToken: cancellationToken);
            qq.Messages.Add(new QqMessage
            {
                Text = RenderMenu(text, labels, chatType),
                MenuToken = token
            });
        }

        // 赋值 Qq 会自动清空 oneof 里的 Telegram 分支。
        response.Qq = qq;

        // Telegram 用 toast 展示的提示（如「请至少勾选一个游戏」）在 QQ 无对应形态，
        // 成功响应（Code==0）时并入首条消息文本；错误响应的提示已在正文里，跳过以免重复。
        if (response.Code == 0
            && !string.IsNullOrWhiteSpace(response.CallbackAnswerText)
            && qq.Messages.Count > 0)
        {
            var first = qq.Messages[0];
            first.Text = string.IsNullOrEmpty(first.Text)
                ? response.CallbackAnswerText
                : $"{response.CallbackAnswerText}\n\n{first.Text}";
        }

        return response;
    }

    /// <summary>
    /// 渲染 QQ 编号菜单纯文本。主动推送的菜单（不经 gRPC 边界转换）也走这里，
    /// 保证「回复序号」的提示语和编号形态只有一处定义。
    /// </summary>
    public static string RenderMenu(string text, IReadOnlyList<string> labels, BotChatType chatType)
    {
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(text))
        {
            builder.Append(text.TrimEnd()).Append('\n').Append('\n');
        }

        for (var index = 0; index < labels.Count; index++)
        {
            builder.Append(index + 1).Append(". ").Append(labels[index]).Append('\n');
        }

        builder.Append('\n').Append(chatType == BotChatType.Private
            ? "回复本消息序号，或直接发送序号进行选择。"
            : "回复本消息并发送序号进行选择。");
        return builder.ToString();
    }
}
