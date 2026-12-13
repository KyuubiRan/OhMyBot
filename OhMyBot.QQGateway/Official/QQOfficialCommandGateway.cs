using OhMyBot.Contracts.Grpc;
using OhMyBot.QQBot;

namespace OhMyBot.QQOfficialGateway;

public sealed class QQOfficialCommandGateway(IQQOfficialCommandRouterClient core, QQOfficialGatewayOptions options,
    QQOfficialReferenceCache? references = null, QQOfficialMediaTransfer? mediaTransfer = null)
{
    private readonly Lock _lock = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly SemaphoreSlim _profileGate = new(1, 1);
    private readonly Dictionary<string, (string Signature, DateTimeOffset Expires)> _profiles = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, RouteDescriptor> _routes = new Dictionary<string, RouteDescriptor>(StringComparer.OrdinalIgnoreCase);

    public Task WaitUntilReadyAsync(CancellationToken cancellationToken = default) => _ready.Task.WaitAsync(cancellationToken);

    public async Task<int> ReloadAsync(CancellationToken cancellationToken = default)
    {
        await _refresh.WaitAsync(cancellationToken);
        try
        {
            var response = await core.GetRoutesAsync(new GetRoutesRequest
            {
                // Core的版本是进程内计数，重启可能重复；全量拉取避免相同版本下缓存陈旧。
                Platform = BotPlatform.QqOfficial, BotInstanceId = options.BotInstanceId, CurrentVersion = 0
            }, cancellationToken);
            if (!response.NotModified)
            {
                var routes = new Dictionary<string, RouteDescriptor>(StringComparer.OrdinalIgnoreCase);
                foreach (var route in response.Routes.Where(route => (route.SupportPlatforms & 4) != 0))
                {
                    routes[route.Command] = route;
                    foreach (var alias in route.Aliases) routes[NormalizeKey(alias)] = route;
                }
                lock (_lock) _routes = routes;
            }
            _ready.TrySetResult();
            lock (_lock) return _routes.Values.Select(r => r.Command).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        }
        finally { _refresh.Release(); }
    }

    public async Task<CommandResponse> ExecuteAsync(QQOfficialInboundMessage incoming, CancellationToken cancellationToken = default)
    {
        var (command, args) = Parse(incoming.Text);
        if (command == "reload")
        {
            var count = await ReloadAsync(cancellationToken);
            return new CommandResponse { Qq = new QqResponse { Messages = { new QqMessage { Text = $"Reloaded {count} routes." } } } };
        }
        RouteDescriptor? route;
        lock (_lock) _routes.TryGetValue(command, out route);
        if (route is null) return new CommandResponse { Qq = new QqResponse() };
        // 群消息中的 <@member_openid> 必须和事件的单个 mentions 成员对应，不能凭正文生成身份。
        if (route.Command is "info" or "setpriv" && incoming.Mention is { } mention
            && (args.Length == 0 || args.Length == 1 && (args[0] == $"<@{mention.Id}>" || args[0] == $"<@!{mention.Id}>")))
        {
            args = [mention.UserId];
            await RecordProfileAsync(new UserProfileRequest
            {
                Platform = BotPlatform.QqOfficial, BotInstanceId = options.BotInstanceId,
                Uid = mention.UserId, Nickname = mention.Nickname ?? string.Empty
            }, cancellationToken);
        }
        var request = new CommandRequest
        {
            Platform = BotPlatform.QqOfficial, BotInstanceId = options.BotInstanceId,
            ChatId = incoming.ChatId, UserId = incoming.UserId, MessageId = incoming.Message.Id,
            Command = route.Command, ChatType = incoming.ChatType,
            Nickname = incoming.Message.Author?.Username ?? string.Empty,
            ReplyToUserId = incoming.ReplyToUserId ?? string.Empty,
            Args = { args }
        };
        if (route.AcceptsReplyMedia && mediaTransfer is not null)
            request.ReplyMedia = await mediaTransfer.DownloadAsync(references?.ResolveAttachments(incoming) ?? incoming.Message.Attachments, cancellationToken);
        return await core.ExecuteCommandAsync(request, cancellationToken);
    }

    public Task<CommandResponse> CallbackAsync(QQOfficialInboundInteraction incoming, CancellationToken cancellationToken = default)
        => core.ExecuteCallbackAsync(new CallbackRequest
        {
            Platform = BotPlatform.QqOfficial, BotInstanceId = options.BotInstanceId,
            ChatId = incoming.ChatId, UserId = incoming.UserId, MessageId = incoming.MessageId,
            CallbackQueryId = incoming.EnvelopeEventId, Payload = incoming.Payload, ChatType = incoming.ChatType
        }, cancellationToken);

    public Task<CommandResponse> SelectAsync(QQOfficialInboundMessage incoming, string? replyToMessageId, CancellationToken cancellationToken = default)
        => core.ExecuteMenuSelectionAsync(new QqMenuSelectionRequest
        {
            Platform = BotPlatform.QqOfficial, BotInstanceId = options.BotInstanceId,
            ChatId = incoming.ChatId, UserId = incoming.UserId, MessageId = incoming.Message.Id,
            ReplyToMessageId = replyToMessageId ?? string.Empty, Selection = incoming.Text, ChatType = incoming.ChatType
        }, cancellationToken);

    public Task<BindQqMenuResponse> BindMenuAsync(string chatId, string messageId, string senderId,
        BotChatType chatType, string token, CancellationToken cancellationToken = default)
        => core.BindMenuAsync(new BindQqMenuRequest
        {
            Platform = BotPlatform.QqOfficial, BotInstanceId = options.BotInstanceId, ChatId = chatId,
            MessageId = messageId, SenderId = senderId, ChatType = chatType, MenuToken = token
        }, cancellationToken);

    public Task<UserProfileResponse> RecordProfileAsync(QQOfficialInboundMessage incoming, CancellationToken cancellationToken = default)
        => RecordProfileAsync(new UserProfileRequest
        {
            Platform = BotPlatform.QqOfficial, BotInstanceId = options.BotInstanceId, Uid = incoming.UserId,
            Nickname = incoming.Message.Author?.Username ?? string.Empty
        }, cancellationToken);

    public async Task RecordSelfProfileAsync(QQBotUser self, CancellationToken cancellationToken = default)
    {
        // /users/@me 的 id 是已知频道用户ID；不能把它臆造为 C2C OpenID。
        if (!string.IsNullOrEmpty(self.Id))
            await RecordProfileAsync(new UserProfileRequest
            {
                Platform = BotPlatform.QqOfficial, BotInstanceId = options.BotInstanceId,
                Uid = QQOfficialAddress.GuildUser(options.AppId, self.Id), Nickname = self.Username ?? string.Empty
            }, cancellationToken);
        if (!string.IsNullOrEmpty(self.UserOpenId))
            await RecordProfileAsync(new UserProfileRequest
            {
                Platform = BotPlatform.QqOfficial, BotInstanceId = options.BotInstanceId,
                Uid = QQOfficialAddress.User(options.AppId, self.UserOpenId), Nickname = self.Username ?? string.Empty
            }, cancellationToken);
    }

    private async Task<UserProfileResponse> RecordProfileAsync(UserProfileRequest request, CancellationToken cancellationToken)
    {
        await _profileGate.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var signature = string.Join('\u001f', request.Username, request.FirstName, request.LastName, request.Nickname);
            if (_profiles.TryGetValue(request.Uid, out var cached) && cached.Signature == signature && cached.Expires > now)
                return new UserProfileResponse { Recorded = true };
            var result = await core.RecordUserProfileAsync(request, cancellationToken);
            if (result.Recorded)
            {
                if (_profiles.Count >= 10_000) _profiles.Remove(_profiles.MinBy(p => p.Value.Expires).Key);
                _profiles[request.Uid] = (signature, now + options.ProfileRecordDedupTtl);
            }
            return result;
        }
        finally { _profileGate.Release(); }
    }

    public bool IsCommand(string text) => Parse(text).Command.Length > 0;

    private (string Command, string[] Args) Parse(string text)
    {
        var value = text.Trim();
        var prefix = Prefixes().FirstOrDefault(p => value.StartsWith(p, StringComparison.Ordinal));
        if (prefix is null) return (string.Empty, []);
        var parts = value[prefix.Length..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? (string.Empty, []) : (parts[0].ToLowerInvariant(), parts[1..]);
    }

    private string NormalizeKey(string key)
    {
        key = key.Trim();
        var prefix = Prefixes().FirstOrDefault(p => key.StartsWith(p, StringComparison.Ordinal));
        return (prefix is null ? key : key[prefix.Length..]).ToLowerInvariant();
    }

    private IEnumerable<string> Prefixes() => options.CommandPrefixes.Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(p => p.Trim()).Distinct(StringComparer.Ordinal).OrderByDescending(p => p.Length);
}
