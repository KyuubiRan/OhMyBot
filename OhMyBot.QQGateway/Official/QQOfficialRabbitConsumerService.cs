using System.Text.Json;
using OhMyBot.Contracts.Events;
using OhMyBot.Contracts.Grpc;
using OhMyBot.Contracts.Messaging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace OhMyBot.QQOfficialGateway;

public sealed class QQOfficialRabbitConsumerService(
    QQOfficialCommandGateway gateway,
    QQOfficialMessageSender sender,
    QQOfficialGatewayOptions options,
    IOptionsMonitor<RabbitMqOptions> rabbitOptions,
    ILogger<QQOfficialRabbitConsumerService> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await ConsumeAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                QQOfficialErrorLogging.Warning(logger, "RabbitMQ consumer", exception);
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }
    }

    private async Task ConsumeAsync(CancellationToken cancellationToken)
    {
        var settings = rabbitOptions.Get("QQOfficial");
        var factory = new ConnectionFactory
        {
            HostName = settings.HostName, Port = settings.Port, UserName = settings.UserName,
            Password = settings.Password, VirtualHost = settings.VirtualHost
        };
        await using var connection = await factory.CreateConnectionAsync(cancellationToken);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
        await channel.ExchangeDeclareAsync(settings.NotificationExchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: cancellationToken);
        var queueName = string.IsNullOrWhiteSpace(settings.NotificationQueue)
            ? $"ohmybot.qq-official.{options.AppId}.{options.BotInstanceId}" : settings.NotificationQueue;
        await channel.QueueDeclareAsync(queueName, durable: true, exclusive: false, autoDelete: false, cancellationToken: cancellationToken);
        await channel.QueueBindAsync(queueName, settings.NotificationExchange, RouteChangedEvent.EventType, cancellationToken: cancellationToken);
        await channel.QueueBindAsync(queueName, settings.NotificationExchange, BotNotificationEvent.QqOfficialEventType, cancellationToken: cancellationToken);
        await channel.BasicQosAsync(0, 8, false, cancellationToken);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, args) =>
        {
            try
            {
                if (args.RoutingKey == RouteChangedEvent.EventType)
                {
                    await gateway.ReloadAsync(cancellationToken);
                }
                else
                {
                    var notification = JsonSerializer.Deserialize<BotNotificationEvent>(args.Body.Span, JsonOptions);
                    if (notification is { Platform: BotPlatform.QqOfficial, Type: BotNotificationEvent.QqOfficialEventType }
                        && notification.BotInstanceId == options.BotInstanceId)
                        await sender.SendNotificationAsync(notification, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                // 不重放结果不明的发消息POST，避免网络超时后重复推送。
                QQOfficialErrorLogging.Warning(logger, "notification", exception);
            }
            await channel.BasicAckAsync(args.DeliveryTag, false, cancellationToken);
        };
        await channel.BasicConsumeAsync(queueName, autoAck: false, consumer, cancellationToken);
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }
}
