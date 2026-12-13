using OhMyBot.Logging;
using OhMyBot.QQGateway;
using OhMyBot.QQOfficialGateway;

var builder = Host.CreateApplicationBuilder(args);
var mode = QQGatewayModes.Parse(builder.Configuration["QQ:Mode"]);
if (!mode.UsesOfficial())
{
    // 兼容原 OneBot 进程：不配置官方凭据，不创建 HTTP 监听。
    builder.Logging.AddOhMyBotFileLogging(builder.Configuration);
    builder.Services.AddQQGateway(builder.Configuration, mode);
    await builder.Build().RunAsync();
}
else
{
    var webBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args, EnvironmentName = builder.Environment.EnvironmentName,
        ContentRootPath = builder.Environment.ContentRootPath
    });
    ((IDisposable)builder.Configuration).Dispose();
    if (string.IsNullOrWhiteSpace(webBuilder.Configuration[WebHostDefaults.ServerUrlsKey]))
        webBuilder.WebHost.UseUrls("http://127.0.0.1:5210");
    webBuilder.Logging.AddOhMyBotFileLogging(webBuilder.Configuration);
    webBuilder.Services.AddQQGateway(webBuilder.Configuration, mode);
    // HTTP body 在端点有界读取；Kestrel 同样限制请求，超大请求在读取前拒绝。
    var maxBody = webBuilder.Configuration.GetValue<long?>("QQOfficial:MaxWebhookBodyBytes") ?? 1_048_576;
    webBuilder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = maxBody);
    await using var app = webBuilder.Build();
    app.MapOfficialQQ();
    await app.RunAsync();
}
