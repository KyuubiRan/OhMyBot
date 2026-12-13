using OhMyBot.QQBot;

namespace OhMyBot.QQOfficialGateway;

public enum QQOfficialKeyboardMode { Native, Numbered }

public sealed class QQOfficialGatewayOptions
{
    public string AppId { get; set; } = string.Empty;
    public string AppSecret { get; set; } = string.Empty;
    public string AppIdFile { get; set; } = string.Empty;
    public string AppSecretFile { get; set; } = string.Empty;
    public string ApiBaseUri { get; set; } = "https://api.bot.qq.com/";
    public string TokenEndpointUri { get; set; } = "https://api.bot.qq.com/app/getAppAccessToken";
    public string BotInstanceId { get; set; } = "qq-official-default";
    public string CoreGrpcAddress { get; set; } = "http://localhost:5100";
    public string CoreAccessToken { get; set; } = string.Empty;
    public string WebhookPath { get; set; } = "/qq/webhook";
    public string[] CommandPrefixes { get; set; } = ["/", "!", "."];
    public int QueueCapacity { get; set; } = 256;
    public int MaxConcurrentMessages { get; set; } = 4;
    public int MaxWebhookBodyBytes { get; set; } = 1_048_576;
    public int MessageChunkSize { get; set; } = 2000;
    public int MaxDeduplicationEntries { get; set; } = 10_000;
    public TimeSpan DeduplicationTtl { get; set; } = TimeSpan.FromHours(1);
    public TimeSpan RouteRefreshInterval { get; set; } = TimeSpan.FromSeconds(30);
    public bool RabbitMqEnabled { get; set; } = true;
    public bool WebSocketEnabled { get; set; }
    public long WebSocketIntents { get; set; } = QQBotIntents.GroupAndC2C;
    public int WebSocketShardId { get; set; }
    public int WebSocketShardCount { get; set; } = 1;
    public QQOfficialKeyboardMode KeyboardMode { get; set; } = QQOfficialKeyboardMode.Native;
    public bool RecallReplacedPanels { get; set; }
    public TimeSpan ProfileRecordDedupTtl { get; set; } = TimeSpan.FromMinutes(30);

    public void LoadCredentialFiles()
    {
        if (string.IsNullOrWhiteSpace(AppId) && !string.IsNullOrWhiteSpace(AppIdFile))
            AppId = ReadCredentialFile(AppIdFile, "AppIdFile");
        if (string.IsNullOrWhiteSpace(AppSecret) && !string.IsNullOrWhiteSpace(AppSecretFile))
            AppSecret = ReadCredentialFile(AppSecretFile, "AppSecretFile");
    }

    private static string ReadCredentialFile(string path, string setting)
    {
        if (path.StartsWith("~/", StringComparison.Ordinal))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 16_384) throw new InvalidOperationException($"QQOfficial:{setting} 文件过大。");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Trim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new InvalidOperationException($"QQOfficial:{setting} 无法读取。");
        }
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(AppId) || !AppId.All(char.IsAsciiDigit))
            throw new InvalidOperationException("QQOfficial:AppId 必须是机器人 AppID。");
        if (string.IsNullOrWhiteSpace(AppSecret))
            throw new InvalidOperationException("QQOfficial:AppSecret 未配置。");
        if (string.IsNullOrWhiteSpace(BotInstanceId) || BotInstanceId.Any(char.IsControl))
            throw new InvalidOperationException("BotInstanceId 无效。");
        if (!WebhookPath.StartsWith('/') || WebhookPath.Contains('?') || WebhookPath.Contains('#'))
            throw new InvalidOperationException("QQOfficial:WebhookPath 必须是绝对路径。");
        if ((WebSocketIntents & QQBotIntents.GuildMessages) != 0 && (WebSocketIntents & QQBotIntents.PublicGuildMessages) != 0)
            throw new InvalidOperationException("QQOfficial:WebSocketIntents 不能同时订阅私域和公域频道消息。");
        if (QueueCapacity is < 1 or > 100_000 || MaxConcurrentMessages is < 1 or > 128
            || MaxWebhookBodyBytes is < 1024 or > 16_777_216 || MessageChunkSize is < 128 or > 4000
            || MaxDeduplicationEntries < QueueCapacity || DeduplicationTtl <= TimeSpan.Zero
            || RouteRefreshInterval <= TimeSpan.Zero || ProfileRecordDedupTtl <= TimeSpan.Zero || CommandPrefixes.All(string.IsNullOrWhiteSpace)
            || WebSocketIntents < 0 || WebSocketShardCount is < 1 or > 128 || WebSocketShardId < 0 || WebSocketShardId >= WebSocketShardCount
            || !Enum.IsDefined(KeyboardMode))
            throw new InvalidOperationException("QQOfficial 消息处理限制配置无效。");
    }
}
