using OhMyBot.QQBot;

namespace OhMyBot.QQOfficialGateway;

public sealed class QQOfficialInboundWorker(
    QQOfficialInboundQueue queue,
    QQOfficialCommandGateway gateway,
    QQOfficialUpdateHandler handler,
    IHostApplicationLifetime lifetime,
    ILogger<QQOfficialInboundWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var registration = lifetime.ApplicationStopping.Register(queue.Complete);
        try
        {
            await gateway.WaitUntilReadyAsync(stoppingToken);
            await Task.WhenAll(Enumerable.Range(0, queue.PartitionCount).Select(partition => ReadAsync(partition, stoppingToken)));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { queue.Complete(); }
    }

    private async Task ReadAsync(int partition, CancellationToken cancellationToken)
    {
        await foreach (var evt in queue.ReadPartitionAsync(partition, cancellationToken))
        {
            try { await handler.HandleAsync(evt, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                QQOfficialErrorLogging.Warning(logger, "event processing", exception);
            }
        }
    }
}

public sealed class QQOfficialRouteRefreshService(
    QQOfficialCommandGateway gateway,
    IQQBotClient client,
    QQOfficialBotIdentity identity,
    QQOfficialGatewayOptions options,
    ILogger<QQOfficialRouteRefreshService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        QQBotUser? self = null;
        int? previousCount = null;
        logger.LogInformation("QQ official keyboard mode {Mode}, RecallReplacedPanels={RecallReplacedPanels}.",
            options.KeyboardMode, options.RecallReplacedPanels);
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = options.RouteRefreshInterval;
            try
            {
                // bot=true 可过滤普通自消息；已知自身ID后还能安全移除频道自身mention。
                if (self is null)
                {
                    try { self = await client.GetMeAsync(stoppingToken); identity.UserId = self.Id; }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        QQOfficialErrorLogging.Warning(logger, "self identity", exception);
                    }
                }
                if (self is not null) await gateway.RecordSelfProfileAsync(self, stoppingToken);
                var count = await gateway.ReloadAsync(stoppingToken);
                if (count != previousCount)
                    logger.LogInformation("QQ official loaded {Count} command routes.", count);
                previousCount = count;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                QQOfficialErrorLogging.Warning(logger, "route refresh", exception);
                delay = TimeSpan.FromSeconds(5);
            }
            await Task.Delay(delay, stoppingToken);
        }
    }
}
