using System.Text.Json;
using Microsoft.Extensions.Options;
using OhMyBot.Contracts.Events;
using OhMyBot.Contracts.Grpc;
using OhMyBot.Contracts.Messaging;
using RabbitMQ.Client;
using OhMyBot.Core.Commanding.Qq;

namespace OhMyBot.Core.Infrastructure.Messaging;

/// <summary>
/// Core 到网关的出站发布器（Singleton），走通知 exchange：既发用户通知，也发平台审批决定。
/// 自动签到一轮会按 delivery 逐条调用本类，因此连接和 channel 惰性建立后复用，
/// 只在首次建立时 declare exchange；发送失败即丢弃当前连接，下次调用重建。
/// </summary>
public sealed class RabbitMqNotificationPublisher(
    IOptions<RabbitMqOptions> options,
    TimeProvider timeProvider,
    ILogger<RabbitMqNotificationPublisher> logger,
    QqMenuConverter? qqMenuConverter = null) :
    INotificationPublisher,
    ICommandProgressPublisher,
    IPlatformRequestDecisionPublisher,
    IAsyncDisposable
{
    private readonly RabbitMqOptions _options = options.Value;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private IConnection? _connection;
    private IChannel? _channel;
    private bool _disposed;

    public async Task PublishAsync(
        BotPlatform platform,
        string botInstanceId,
        string chatId,
        IReadOnlyList<string> messages,
        IReadOnlyList<string>? menuTokens = null,
        CancellationToken cancellationToken = default)
    {
        var notification = BotNotificationEvent.Create(
            platform,
            botInstanceId,
            chatId,
            messages,
            timeProvider.GetUtcNow(),
            menuTokens);
        await PublishCoreAsync(notification.Type, notification, platform, cancellationToken);
    }

    public async Task PublishTelegramAsync(
        string botInstanceId,
        string chatId,
        IReadOnlyList<string> messages,
        CancellationToken cancellationToken = default)
    {
        await PublishAsync(BotPlatform.Telegram, botInstanceId, chatId, messages, null, cancellationToken);
    }

    public async Task PublishInteractiveAsync(
        BotPlatform platform,
        string botInstanceId,
        string chatId,
        IReadOnlyList<string> messages,
        IReadOnlyList<BotNotificationKeyboard?>? keyboards,
        IReadOnlyList<string>? menuTokens = null,
        IReadOnlyList<string>? fallbackMessages = null,
        CancellationToken cancellationToken = default)
    {
        var notification = BotNotificationEvent.Create(platform, botInstanceId, chatId, messages,
            timeProvider.GetUtcNow(), menuTokens, keyboards, fallbackMessages);
        if (qqMenuConverter is not null)
            notification = await qqMenuConverter.ToOfficialNotificationAsync(notification, cancellationToken);
        await PublishCoreAsync(notification.Type, notification, platform, cancellationToken);
    }

    public async Task PublishProgressAsync(
        BotPlatform platform,
        string botInstanceId,
        string chatId,
        string message,
        string messageKey,
        string? editMessageId = null,
        CancellationToken cancellationToken = default)
    {
        var notification = BotNotificationEvent.Progress(
            platform,
            botInstanceId,
            chatId,
            message,
            messageKey,
            editMessageId,
            timeProvider.GetUtcNow());
        await PublishCoreAsync(notification.Type, notification, platform, cancellationToken);
    }

    public async Task PublishProgressWithSourceAsync(
        BotPlatform platform,
        string botInstanceId,
        string chatId,
        string message,
        string messageKey,
        string? editMessageId = null,
        string? sourceMessageId = null,
        string? sourceEventId = null,
        CancellationToken cancellationToken = default)
    {
        var notification = BotNotificationEvent.Progress(platform, botInstanceId, chatId, message, messageKey,
            editMessageId, timeProvider.GetUtcNow(), sourceMessageId, sourceEventId);
        await PublishCoreAsync(notification.Type, notification, platform, cancellationToken);
    }

    public async Task PublishAsync(
        BotPlatform platform,
        string botInstanceId,
        PlatformRequestKind kind,
        string flag,
        bool approve,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var decision = PlatformRequestDecisionEvent.Create(
            platform,
            botInstanceId,
            kind,
            flag,
            approve,
            reason,
            timeProvider.GetUtcNow());
        await PublishCoreAsync(decision.Type, decision, platform, cancellationToken);
    }

    private async Task PublishCoreAsync<TPayload>(
        string routingKey,
        TPayload payload,
        BotPlatform platform,
        CancellationToken cancellationToken)
    {
        try
        {
            var channel = await EnsureChannelAsync(cancellationToken);
            var body = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);

            await channel.BasicPublishAsync(
                _options.NotificationExchange,
                routingKey,
                mandatory: false,
                basicProperties: new BasicProperties
                {
                    ContentType = "application/json",
                    Persistent = true
                },
                body: body,
                cancellationToken: cancellationToken);
        }
        catch (Exception exception)
        {
            // 连接可能已断开，丢弃当前连接让下次调用重建，避免卡在坏连接上。
            await ResetConnectionAsync();
            logger.LogError(exception, "Failed to publish {Platform} message {RoutingKey}.", platform, routingKey);
        }
    }

    private async Task<IChannel> EnsureChannelAsync(CancellationToken cancellationToken)
    {
        if (_channel is { IsOpen: true } existing)
        {
            return existing;
        }

        await _connectionGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_channel is { IsOpen: true } current)
            {
                return current;
            }

            await CloseAsync();

            var factory = new ConnectionFactory
            {
                HostName = _options.HostName,
                Port = _options.Port,
                UserName = _options.UserName,
                Password = _options.Password,
                VirtualHost = _options.VirtualHost
            };

            _connection = await factory.CreateConnectionAsync(cancellationToken);
            _channel = await _connection.CreateChannelAsync(cancellationToken: cancellationToken);
            await _channel.ExchangeDeclareAsync(
                _options.NotificationExchange,
                ExchangeType.Topic,
                durable: true,
                autoDelete: false,
                cancellationToken: cancellationToken);
            return _channel;
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    private async Task ResetConnectionAsync()
    {
        await _connectionGate.WaitAsync();
        try
        {
            await CloseAsync();
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    private async Task CloseAsync()
    {
        if (_channel is not null)
        {
            try
            {
                await _channel.DisposeAsync();
            }
            catch (Exception exception)
            {
                logger.LogDebug(exception, "Failed to dispose RabbitMQ channel.");
            }

            _channel = null;
        }

        if (_connection is not null)
        {
            try
            {
                await _connection.DisposeAsync();
            }
            catch (Exception exception)
            {
                logger.LogDebug(exception, "Failed to dispose RabbitMQ connection.");
            }

            _connection = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await ResetConnectionAsync();
        _connectionGate.Dispose();
    }
}
