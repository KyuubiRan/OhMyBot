using Microsoft.Extensions.Caching.Distributed;
using OhMyBot.Contracts.Events;
using OhMyBot.Contracts.Grpc;
using OhMyBot.Core.Infrastructure.Messaging;

namespace OhMyBot.Core.Host.Plugins;

// 插件用工厂把宿主单例注入自己的容器时，DI 会在卸载时释放工厂返回的对象。
// 对跨容器共享的缓存和发布器只提供业务接口，释放权始终留在宿主根容器。
internal sealed class PluginHostServiceProvider(IServiceProvider root) : IKeyedServiceProvider
{
    private readonly Lazy<IDistributedCache?> _cache = new(() =>
        root.GetService<IDistributedCache>() is { } cache ? new Cache(cache) : null);
    private readonly Lazy<INotificationPublisher?> _notifications = new(() =>
        root.GetService<INotificationPublisher>() is { } publisher ? new Notifications(publisher) : null);
    private readonly Lazy<ICommandProgressPublisher?> _progress = new(() =>
        root.GetService<ICommandProgressPublisher>() is { } publisher ? new Progress(publisher) : null);
    private readonly Lazy<IPlatformRequestDecisionPublisher?> _decisions = new(() =>
        root.GetService<IPlatformRequestDecisionPublisher>() is { } publisher ? new Decisions(publisher) : null);

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(IDistributedCache)) return _cache.Value;
        if (serviceType == typeof(INotificationPublisher)) return _notifications.Value;
        if (serviceType == typeof(ICommandProgressPublisher)) return _progress.Value;
        if (serviceType == typeof(IPlatformRequestDecisionPublisher)) return _decisions.Value;
        if (serviceType == typeof(IServiceProvider)) return this;
        return root.GetService(serviceType);
    }

    public object? GetKeyedService(Type serviceType, object? serviceKey)
        => serviceKey is null ? GetService(serviceType) : root.GetKeyedService(serviceType, serviceKey);

    public object GetRequiredKeyedService(Type serviceType, object? serviceKey)
        => serviceKey is null ? this.GetRequiredService(serviceType) : root.GetRequiredKeyedService(serviceType, serviceKey);

    private sealed class Cache(IDistributedCache inner) : IDistributedCache
    {
        public byte[]? Get(string key) => inner.Get(key);
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => inner.GetAsync(key, token);
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => inner.Set(key, value, options);
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
            => inner.SetAsync(key, value, options, token);
        public void Refresh(string key) => inner.Refresh(key);
        public Task RefreshAsync(string key, CancellationToken token = default) => inner.RefreshAsync(key, token);
        public void Remove(string key) => inner.Remove(key);
        public Task RemoveAsync(string key, CancellationToken token = default) => inner.RemoveAsync(key, token);
    }

    private sealed class Notifications(INotificationPublisher inner) : INotificationPublisher
    {
        public Task PublishAsync(BotPlatform platform, string botInstanceId, string chatId, IReadOnlyList<string> messages,
            IReadOnlyList<string>? menuTokens = null, CancellationToken cancellationToken = default)
            => inner.PublishAsync(platform, botInstanceId, chatId, messages, menuTokens, cancellationToken);

        public Task PublishTelegramAsync(string botInstanceId, string chatId, IReadOnlyList<string> messages,
            CancellationToken cancellationToken = default)
            => inner.PublishTelegramAsync(botInstanceId, chatId, messages, cancellationToken);

        public Task PublishInteractiveAsync(BotPlatform platform, string botInstanceId, string chatId,
            IReadOnlyList<string> messages, IReadOnlyList<BotNotificationKeyboard?>? keyboards,
            IReadOnlyList<string>? menuTokens = null, IReadOnlyList<string>? fallbackMessages = null,
            CancellationToken cancellationToken = default)
            => inner.PublishInteractiveAsync(platform, botInstanceId, chatId, messages, keyboards, menuTokens,
                fallbackMessages, cancellationToken);
    }

    private sealed class Progress(ICommandProgressPublisher inner) : ICommandProgressPublisher
    {
        public Task PublishProgressAsync(BotPlatform platform, string botInstanceId, string chatId, string message,
            string messageKey, string? editMessageId = null, CancellationToken cancellationToken = default)
            => inner.PublishProgressAsync(platform, botInstanceId, chatId, message, messageKey, editMessageId, cancellationToken);

        public Task PublishProgressWithSourceAsync(BotPlatform platform, string botInstanceId, string chatId, string message,
            string messageKey, string? editMessageId = null, string? sourceMessageId = null, string? sourceEventId = null,
            CancellationToken cancellationToken = default)
            => inner.PublishProgressWithSourceAsync(platform, botInstanceId, chatId, message, messageKey,
                editMessageId, sourceMessageId, sourceEventId, cancellationToken);
    }

    private sealed class Decisions(IPlatformRequestDecisionPublisher inner) : IPlatformRequestDecisionPublisher
    {
        public Task PublishAsync(BotPlatform platform, string botInstanceId, PlatformRequestKind kind, string flag,
            bool approve, string reason, CancellationToken cancellationToken = default)
            => inner.PublishAsync(platform, botInstanceId, kind, flag, approve, reason, cancellationToken);
    }
}
