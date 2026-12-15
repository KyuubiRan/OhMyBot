using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OhMyBot.Contracts.Events;
using OhMyBot.Contracts.Grpc;
using OhMyBot.Core.Host.Plugins;
using OhMyBot.Core.Infrastructure.Messaging;
using OhMyBot.Core.Infrastructure.UserProfiles;
using OhMyBot.Plugin.Abstractions;

namespace OhMyBot.Tests;

[TestClass]
public sealed class PluginServiceLifetimeTests
{
    [TestMethod]
    public async Task DisposingPluginGenerationsKeepsHostProfileCacheAlive()
    {
        var cache = new TrackedCache();
        await using (var host = new ServiceCollection()
            .AddSingleton<IDistributedCache>(_ => cache)
            .BuildServiceProvider())
        {
            var services = new PluginHostServices(host, _ => null);
            var profiles = new DistributedUserProfileCache(cache, Options.Create(new UserProfileCacheOptions()));
            var profile = UserProfileCacheEntry.PersistedProfile(new UserProfileUpdate(
                BotPlatform.QqOfficial, "qqbot:123:user:example", null, null, null, "测试"));
            await profiles.SetAsync(profile);

            for (var generation = 0; generation < 2; generation++)
            {
                await using (var plugin = CreatePluginProvider(services))
                {
                    var borrowed = plugin.GetRequiredService<IDistributedCache>();
                    await borrowed.SetStringAsync("plugin", "value");
                    Assert.AreEqual("value", await cache.GetStringAsync("plugin"));
                }

                Assert.AreEqual(0, cache.DisposeCount);
                Assert.AreEqual(profile, await profiles.GetAsync(profile.Profile.Platform, profile.Profile.Uid));
            }
        }
        Assert.AreEqual(1, cache.DisposeCount);
    }

    [TestMethod]
    public async Task DisposingPluginLeavesAllHostPublisherContractsUsable()
    {
        var publisher = new TrackedPublisher();
        await using (var host = new ServiceCollection()
            .AddSingleton<INotificationPublisher>(_ => publisher)
            .AddSingleton<ICommandProgressPublisher>(publisher)
            .AddSingleton<IPlatformRequestDecisionPublisher>(publisher)
            .BuildServiceProvider())
        {
            var services = new PluginHostServices(host, _ => null);
            await using (var plugin = CreatePluginProvider(services))
            {
                await plugin.GetRequiredService<INotificationPublisher>().PublishInteractiveAsync(
                    BotPlatform.QqOfficial, "bot", "chat", ["panel"], [new BotNotificationKeyboard([])]);
                await plugin.GetRequiredService<ICommandProgressPublisher>().PublishProgressWithSourceAsync(
                    BotPlatform.QqOfficial, "bot", "chat", "running", "key", sourceEventId: "event");
                await plugin.GetRequiredService<IPlatformRequestDecisionPublisher>().PublishAsync(
                    BotPlatform.Qq, "bot", default, "request", false, "reason");
            }
            Assert.AreEqual(0, publisher.DisposeCount);
            await host.GetRequiredService<INotificationPublisher>().PublishTelegramAsync("bot", "chat", ["after"]);
            CollectionAssert.AreEqual(new[] { "keyboard", "event", "request", "after" }, publisher.Calls);
        }
        Assert.AreEqual(1, publisher.DisposeCount);
    }

    // 与插件实际注册方式一致。DI 会跟踪工厂返回的 IDisposable / IAsyncDisposable。
    private static ServiceProvider CreatePluginProvider(IPluginHostServices host) => new ServiceCollection()
        .AddSingleton(host)
        .AddSingleton<IDistributedCache>(Resolve<IDistributedCache>)
        .AddSingleton<INotificationPublisher>(Resolve<INotificationPublisher>)
        .AddSingleton<ICommandProgressPublisher>(Resolve<ICommandProgressPublisher>)
        .AddSingleton<IPlatformRequestDecisionPublisher>(Resolve<IPlatformRequestDecisionPublisher>)
        .BuildServiceProvider();

    private static T Resolve<T>(IServiceProvider plugin) where T : class
        => plugin.GetRequiredService<IPluginHostServices>().Services.GetRequiredService<T>();

    private sealed class TrackedCache() : MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())), IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }

    private sealed class TrackedPublisher : INotificationPublisher, ICommandProgressPublisher,
        IPlatformRequestDecisionPublisher, IAsyncDisposable
    {
        public List<string> Calls { get; } = [];
        public int DisposeCount { get; private set; }
        public ValueTask DisposeAsync() { DisposeCount++; return ValueTask.CompletedTask; }

        public Task PublishAsync(BotPlatform platform, string botInstanceId, string chatId, IReadOnlyList<string> messages,
            IReadOnlyList<string>? menuTokens = null, CancellationToken cancellationToken = default)
            => throw new AssertFailedException("Interactive notification was downgraded.");

        public Task PublishInteractiveAsync(BotPlatform platform, string botInstanceId, string chatId,
            IReadOnlyList<string> messages, IReadOnlyList<BotNotificationKeyboard?>? keyboards,
            IReadOnlyList<string>? menuTokens = null, IReadOnlyList<string>? fallbackMessages = null,
            CancellationToken cancellationToken = default)
        {
            Assert.IsNotNull(keyboards?.Single());
            Calls.Add("keyboard");
            return Task.CompletedTask;
        }

        public Task PublishTelegramAsync(string botInstanceId, string chatId, IReadOnlyList<string> messages,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(messages.Single());
            return Task.CompletedTask;
        }

        public Task PublishProgressAsync(BotPlatform platform, string botInstanceId, string chatId, string message,
            string messageKey, string? editMessageId = null, CancellationToken cancellationToken = default)
            => throw new AssertFailedException("Progress lost its source event.");

        public Task PublishProgressWithSourceAsync(BotPlatform platform, string botInstanceId, string chatId,
            string message, string messageKey, string? editMessageId = null, string? sourceMessageId = null,
            string? sourceEventId = null, CancellationToken cancellationToken = default)
        {
            Calls.Add(sourceEventId!);
            return Task.CompletedTask;
        }

        public Task PublishAsync(BotPlatform platform, string botInstanceId, PlatformRequestKind kind, string flag,
            bool approve, string reason, CancellationToken cancellationToken = default)
        {
            Calls.Add(flag);
            return Task.CompletedTask;
        }
    }
}
