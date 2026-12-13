using OhMyBot.Contracts.Grpc;
using OhMyBot.QQBot;

namespace OhMyBot.QQOfficialGateway;

public sealed class QQOfficialUpdateHandler(
    QQOfficialMessageMapper mapper,
    QQOfficialCommandGateway gateway,
    QQOfficialReferenceCache references,
    QQOfficialMessageSender sender,
    ILogger<QQOfficialUpdateHandler> logger, QQOfficialGatewayOptions? options = null,
    QQOfficialInteractionAcknowledger? acknowledger = null)
{
    public async Task HandleAsync(QQBotEvent evt, CancellationToken cancellationToken = default)
    {
        if (options is not null && QQOfficialInteraction.TryMap(evt, options, references, out var interaction))
        {
            references.RememberInteraction(interaction);
            if (acknowledger is not null) _ = acknowledger.BeginAsync(evt);
            CommandResponse callbackResponse;
            try { callbackResponse = await gateway.CallbackAsync(interaction, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error) { callbackResponse = Failure(error); }
            await sender.SendInteractionResponseAsync(interaction, callbackResponse, cancellationToken);
            return;
        }
        if (!mapper.TryMap(evt, out var incoming)) return;
        references.RememberIncoming(incoming);
        incoming = incoming with { ReplyToUserId = references.ResolveAuthor(incoming) };
        try { await gateway.RecordProfileAsync(incoming, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) { QQOfficialErrorLogging.Warning(logger, "user profile", error); }
        if (string.IsNullOrWhiteSpace(incoming.Text)) return;
        var reference = references.Resolve(incoming);
        var selection = incoming.Text.Length <= 3 && incoming.Text.All(char.IsAsciiDigit)
            && int.TryParse(incoming.Text, out var number) && number > 0;
        var isMenu = selection && (reference is not null
            || (incoming.ChatType == BotChatType.Private && !QQOfficialReferenceCache.HasReference(incoming.Message)));
        var isCommand = gateway.IsCommand(incoming.Text);
        if (!isMenu && !isCommand) return;

        CommandResponse response;
        try
        {
            // Core 是权限、身份、路由及菜单选择的权威；网关只规范化平台输入。
            response = isMenu
                ? await gateway.SelectAsync(incoming, reference, cancellationToken)
                : await gateway.ExecuteAsync(incoming, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            response = Failure(exception);
        }
        // 发送失败交给外层记录，不能再发送一次以免超时后的不确定结果造成重复消息。
        await sender.SendResponseAsync(incoming, response, cancellationToken);
    }

    private CommandResponse Failure(Exception error)
    {
        var errorId = QQOfficialErrorLogging.Warning(logger, "Core call", error);
        var text = error is QQOfficialMediaException media ? media.UserMessage : $"命令处理暂时失败，请稍后重试。（错误 id: {errorId}）";
        return new CommandResponse
        {
            Code = 1,
            Qq = new QqResponse { Messages = { new QqMessage { Text = text } } }
        };
    }
}
