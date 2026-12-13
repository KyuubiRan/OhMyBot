using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OhMyBot.Contracts.Messaging;
using OhMyBot.OneBotV11;
using OhMyBot.QQGateway;
using OhMyBot.QQOfficialGateway;

namespace OhMyBot.Tests;

[TestClass]
public sealed class QQGatewayHostingTests
{
    [TestMethod]
    public async Task ExistingConfigurationDefaultsToOneBotWithoutOfficialCredentials()
    {
        var builder = CreateBuilder();
        builder.Configuration["QQOfficial:AppIdFile"] = "/missing/unused-when-onebot";
        builder.Configuration["QQ:BotInstanceId"] = "ignored-nested-instance";
        builder.Configuration["QQ:CoreGrpcAddress"] = "http://unused.invalid:1234";
        var mode = QQGatewayModes.Parse(builder.Configuration["QQ:Mode"]);
        Assert.AreEqual(QQGatewayMode.OneBot, mode);
        builder.Services.AddQQGateway(builder.Configuration, mode);
        await using var provider = builder.Services.BuildServiceProvider();
        Assert.IsNotNull(provider.GetService<IOneBotClient>());
        Assert.AreEqual("qq-default", provider.GetRequiredService<IOptions<QQGatewayOptions>>().Value.BotInstanceId);
        Assert.AreEqual("http://localhost:5100", provider.GetRequiredService<IOptions<QQGatewayOptions>>().Value.CoreGrpcAddress);
        Assert.IsNull(provider.GetService<QQOfficialGatewayOptions>());
        Assert.IsFalse(provider.GetServices<IHostedService>().Any(s => s is QQOfficialInboundWorker));
    }

    [TestMethod]
    public async Task OfficialModeDoesNotStartOneBotOrRequireNapCatSettings()
    {
        var builder = CreateBuilder(official: true);
        builder.Services.AddQQGateway(builder.Configuration, QQGatewayMode.Official);
        await using var provider = builder.Services.BuildServiceProvider();
        Assert.IsNull(provider.GetService<IOneBotClient>());
        Assert.IsNotNull(provider.GetService<QQOfficialUpdateHandler>());
        Assert.IsFalse(provider.GetRequiredService<QQOfficialGatewayOptions>().RecallReplacedPanels);
        Assert.IsFalse(provider.GetServices<IHostedService>().Any(s => s is GatewayWorker));
    }

    [TestMethod]
    public async Task BothModesKeepInstancesAndNotificationQueuesSeparate()
    {
        var builder = CreateBuilder(official: true);
        builder.Configuration["BotInstanceId"] = "legacy-qq";
        builder.Configuration["QQOfficial:RabbitMqEnabled"] = "true";
        builder.Configuration["QQOfficial:RecallReplacedPanels"] = "true";
        builder.Configuration["RabbitMQ:NotificationQueue"] = "legacy-queue";
        builder.Configuration["RabbitMQ:NotificationRoutingKey"] = "notification.qq";
        builder.Services.AddQQGateway(builder.Configuration, QQGatewayMode.Both);
        await using var provider = builder.Services.BuildServiceProvider();
        Assert.AreEqual("legacy-qq", provider.GetRequiredService<IOptions<QQGatewayOptions>>().Value.BotInstanceId);
        Assert.AreEqual("qq-official-default", provider.GetRequiredService<QQOfficialGatewayOptions>().BotInstanceId);
        Assert.IsTrue(provider.GetRequiredService<QQOfficialGatewayOptions>().RecallReplacedPanels);
        Assert.AreEqual("legacy-queue", provider.GetRequiredService<IOptions<RabbitMqOptions>>().Value.NotificationQueue);
        var official = provider.GetRequiredService<IOptionsMonitor<RabbitMqOptions>>().Get("QQOfficial");
        Assert.AreEqual(string.Empty, official.NotificationQueue);
        Assert.AreEqual(string.Empty, official.NotificationRoutingKey);
        Assert.AreEqual("broker.example.invalid", official.HostName);
    }

    [TestMethod]
    public void InvalidModeFailsBeforeStartingAnyProvider()
        => Assert.Throws<InvalidOperationException>(() => QQGatewayModes.Parse("offical"));

    private static HostApplicationBuilder CreateBuilder(bool official = false)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Core:AccessToken"] = "fake-core-token",
            ["RabbitMQ:HostName"] = "broker.example.invalid",
            ["QQOfficial:AppId"] = official ? "12345" : null,
            ["QQOfficial:AppSecret"] = official ? "fake-secret" : null,
            ["QQOfficial:RabbitMqEnabled"] = "false",
            ["QQOfficial:WebSocketEnabled"] = "false"
        });
        return builder;
    }
}
