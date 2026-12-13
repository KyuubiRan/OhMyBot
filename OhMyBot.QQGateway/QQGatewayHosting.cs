using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OhMyBot.Contracts;
using OhMyBot.Contracts.Messaging;
using OhMyBot.OneBotV11;
using OhMyBot.OneBotV11.Transport;
using OhMyBot.QQBot;
using OhMyBot.QQOfficialGateway;

namespace OhMyBot.QQGateway;

public static class QQGatewayHosting
{
    public static void AddQQGateway(this IServiceCollection services, IConfiguration configuration, QQGatewayMode mode)
    {
        var coreToken = GrpcSharedToken.Resolve(configuration["Core:AccessToken"]);
        if (string.IsNullOrWhiteSpace(coreToken))
            throw new InvalidOperationException("Core:AccessToken 未配置，且没有可用的同机 Core 共享令牌。请先启动 Core，跨机部署需显式配置共享令牌。");
        services.TryAddSingleton(TimeProvider.System);
        if (mode.UsesOneBot()) AddOneBot(services, configuration, coreToken);
        if (mode.UsesOfficial()) AddOfficial(services, configuration, coreToken, mode);
    }

    private static void AddOneBot(IServiceCollection services, IConfiguration configuration, string coreToken)
    {
        services.Configure<QQGatewayOptions>(options =>
        {
            configuration.GetSection("QQ").Bind(options);
            options.BotInstanceId = configuration["BotInstanceId"] ?? "qq-default";
            options.CoreGrpcAddress = configuration["Core:GrpcAddress"] ?? "http://localhost:5100";
            options.CoreAccessToken = coreToken;
            options.CommandPrefixes = configuration.GetSection("QQ:CommandPrefixes").Get<string[]>()
                ?? configuration.GetSection("CommandPrefixes").Get<string[]>() ?? options.CommandPrefixes;
        });
        services.AddOptions<RabbitMqOptions>().Bind(configuration.GetSection("RabbitMQ"));
        services.AddSingleton<ICommandRouterClient>(_ => CommandRouterClientFactory.Create(configuration["Core:GrpcAddress"] ?? "http://localhost:5100", coreToken));
        services.AddSingleton<IOneBotClient>(_ =>
        {
            var endpoint = new Uri(configuration["OneBot:Endpoint"] ?? "ws://localhost:3001");
            var token = configuration["OneBot:AccessToken"];
            return endpoint.Scheme.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? OneBotClient.CreateHttpClient(new OneBotHttpOptions { BaseUri = endpoint, AccessToken = token })
                : OneBotClient.CreateWebsocketClient(new OneBotWebSocketOptions { Uri = endpoint, AccessToken = token });
        });
        services.AddSingleton<QQCommandGateway>();
        services.AddSingleton<QQResponseRenderer>();
        services.AddSingleton<QQUpdateHandler>();
        services.AddSingleton<QQRequestEventHandler>();
        services.AddHostedService<GatewayWorker>();
        services.AddHostedService<RouteRefreshConsumerService>();
        services.AddHostedService<QQNotificationConsumerService>();
        services.AddHostedService<QQRequestDecisionConsumerService>();
    }

    private static void AddOfficial(IServiceCollection services, IConfiguration configuration, string coreToken, QQGatewayMode mode)
    {
        var options = new QQOfficialGatewayOptions();
        configuration.GetSection("QQOfficial").Bind(options);
        options.BotInstanceId = configuration["QQOfficial:BotInstanceId"]
            ?? (mode == QQGatewayMode.Official ? configuration["BotInstanceId"] : null) ?? options.BotInstanceId;
        options.CoreGrpcAddress = configuration["Core:GrpcAddress"] ?? options.CoreGrpcAddress;
        options.CoreAccessToken = coreToken;
        options.LoadCredentialFiles();
        options.Validate();
        services.AddSingleton(options);
        services.AddSingleton<IQQOfficialCommandRouterClient>(_ => new QQOfficialCommandRouterClient(options.CoreGrpcAddress, options.CoreAccessToken));
        services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) });
        services.AddSingleton(provider => new QQBotClient(provider.GetRequiredService<HttpClient>(), new QQBotClientOptions
        {
            AppId = options.AppId, AppSecret = options.AppSecret, ApiBaseUri = new Uri(options.ApiBaseUri), TokenEndpointUri = new Uri(options.TokenEndpointUri)
        }));
        services.AddSingleton<IQQBotClient>(provider => provider.GetRequiredService<QQBotClient>());
        services.AddSingleton(_ => new QQBotWebhookProcessor(options.AppId, options.AppSecret,
            options: new QQBotWebhookOptions { MaximumBodyBytes = options.MaxWebhookBodyBytes }));
        services.AddSingleton<QQOfficialBotIdentity>();
        services.AddSingleton<QQOfficialCommandGateway>();
        services.AddSingleton<QQOfficialMessageMapper>();
        services.AddSingleton<QQOfficialReferenceCache>();
        services.AddSingleton<QQOfficialReplyBudget>();
        services.AddSingleton<QQOfficialMessageSender>();
        services.AddSingleton<QQOfficialUpdateHandler>();
        services.AddSingleton<QQOfficialInboundQueue>();
        services.AddSingleton<QQOfficialInteractionAcknowledger>();
        var mediaOptions = new QQOfficialMediaOptions();
        configuration.GetSection("QQOfficial:Media").Bind(mediaOptions);
        services.AddSingleton(mediaOptions);
        services.AddKeyedSingleton<HttpClient>("QQOfficialMedia", (_, _) => QQOfficialMediaTransfer.CreateHttpClient());
        services.AddSingleton(provider => new QQOfficialMediaTransfer(provider.GetRequiredService<QQBotClient>(),
            provider.GetRequiredKeyedService<HttpClient>("QQOfficialMedia"), mediaOptions));
        services.AddHostedService<QQOfficialRouteRefreshService>();
        services.AddHostedService<QQOfficialInboundWorker>();
        if (options.WebSocketEnabled) services.AddHostedService<QQOfficialWebSocketService>();
        if (options.RabbitMqEnabled)
        {
            services.AddOptions<RabbitMqOptions>("QQOfficial").Configure(settings =>
            {
                configuration.GetSection("RabbitMQ").Bind(settings);
                settings.NotificationQueue = settings.NotificationRoutingKey = string.Empty;
                configuration.GetSection("QQOfficial:RabbitMQ").Bind(settings);
            });
            services.AddHostedService<QQOfficialRabbitConsumerService>();
        }
    }

    public static void MapOfficialQQ(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<QQOfficialGatewayOptions>();
        app.MapPost(options.WebhookPath, QQOfficialWebhookEndpoint.HandleAsync);
        app.MapGet("/healthz", () => Results.Json(new { status = "ok" }));
    }
}
