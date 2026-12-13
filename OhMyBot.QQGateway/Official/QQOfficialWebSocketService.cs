using OhMyBot.QQBot;

namespace OhMyBot.QQOfficialGateway;

/// <summary>可选WS通道复用同一验后事件队列，支持需要保持WSS在线的官方接口。</summary>
public sealed class QQOfficialWebSocketService(
    QQBotClient client, QQOfficialGatewayOptions options, QQOfficialInboundQueue queue,
    ILogger<QQOfficialWebSocketService> logger, QQOfficialInteractionAcknowledger acknowledger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var transport = new QQBotWebSocketClient(client, new QQBotWebSocketOptions
        {
            Intents = options.WebSocketIntents | (options.KeyboardMode == QQOfficialKeyboardMode.Native ? QQBotIntents.Interaction : 0),
            ShardId = options.WebSocketShardId, ShardCount = options.WebSocketShardCount
        });
        transport.ConnectionError += error => QQOfficialErrorLogging.Warning(logger, "WebSocket connection", error);
        try { await transport.RunAsync(HandleAsync, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private Task HandleAsync(QQBotEvent evt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (evt.Type is "READY" or "RESUMED")
            logger.LogInformation("QQ official WebSocket {State}.", evt.Type);
        if (queue.TryEnqueue(evt) == QQOfficialEnqueueResult.Unavailable)
            throw new InvalidOperationException("QQ official receive queue is unavailable.");
        _ = acknowledger.BeginAsync(evt);
        return Task.CompletedTask;
    }
}
