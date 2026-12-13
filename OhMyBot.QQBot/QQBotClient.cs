using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OhMyBot.QQBot;

/// <summary>QQ OpenAPI client. The caller owns the HttpClient and must disable automatic redirects.</summary>
public sealed partial class QQBotClient : IQQBotClient, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly Uri _apiBaseUri;
    private readonly Uri _tokenEndpointUri;
    private readonly string _appId;
    private readonly string _appSecret;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _tokenRefreshSkew;
    private readonly int _maximumResponseBytes;
    private readonly bool _ownsHttpClient;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private CachedToken? _cachedToken;

    public QQBotClient(HttpClient httpClient, QQBotClientOptions options, TimeProvider? timeProvider = null)
        : this(httpClient, options, timeProvider, ownsHttpClient: false)
    {
    }

    private QQBotClient(HttpClient httpClient, QQBotClientOptions options, TimeProvider? timeProvider, bool ownsHttpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _httpClient = httpClient;
        _apiBaseUri = options.ApiBaseUri;
        _tokenEndpointUri = options.TokenEndpointUri;
        _appId = options.AppId;
        _appSecret = options.AppSecret;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _tokenRefreshSkew = options.TokenRefreshSkew;
        _maximumResponseBytes = options.MaximumResponseBytes;
        _ownsHttpClient = ownsHttpClient;
    }

    /// <summary>Creates a client with redirects disabled and normal environment/system proxy settings.</summary>
    public static QQBotClient Create(QQBotClientOptions options, TimeProvider? timeProvider = null)
    {
        var httpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        try { return new QQBotClient(httpClient, options, timeProvider, ownsHttpClient: true); }
        catch { httpClient.Dispose(); throw; }
    }

    public Task<QQBotUser> GetMeAsync(CancellationToken cancellationToken = default)
        => SendAsync<QQBotUser>(HttpMethod.Get, "users/@me", cancellationToken: cancellationToken);

    public Task<QQBotGatewayInfo> GetGatewayAsync(CancellationToken cancellationToken = default)
        => SendAsync<QQBotGatewayInfo>(HttpMethod.Get, "gateway", cancellationToken: cancellationToken);

    public Task<QQBotMessage> SendC2CMessageAsync(string userOpenId, QQBotMessageRequest request, CancellationToken cancellationToken = default)
        => SendMessageAsync($"v2/users/{Segment(userOpenId)}/messages", request, cancellationToken);

    public Task<QQBotMessage> SendGroupMessageAsync(string groupOpenId, QQBotMessageRequest request, CancellationToken cancellationToken = default)
        => SendMessageAsync($"v2/groups/{Segment(groupOpenId)}/messages", request, cancellationToken);

    public Task<QQBotMessage> SendChannelMessageAsync(string channelId, QQBotMessageRequest request, CancellationToken cancellationToken = default)
        => SendMessageAsync($"channels/{Segment(channelId)}/messages", request, cancellationToken, channelMessage: true);

    public Task<QQBotMessage> SendDirectMessageAsync(string guildId, QQBotMessageRequest request, CancellationToken cancellationToken = default)
        => SendMessageAsync($"dms/{Segment(guildId)}/messages", request, cancellationToken, channelMessage: true);

    public Task DeleteC2CMessageAsync(string userOpenId, string messageId, CancellationToken cancellationToken = default)
        => SendEmptyAsync(HttpMethod.Delete, $"v2/users/{Segment(userOpenId)}/messages/{Segment(messageId)}", cancellationToken: cancellationToken);

    public Task DeleteGroupMessageAsync(string groupOpenId, string messageId, CancellationToken cancellationToken = default)
        => SendEmptyAsync(HttpMethod.Delete, $"v2/groups/{Segment(groupOpenId)}/messages/{Segment(messageId)}", cancellationToken: cancellationToken);

    public Task DeleteChannelMessageAsync(string channelId, string messageId, bool hideTip = false, CancellationToken cancellationToken = default)
        => SendEmptyAsync(HttpMethod.Delete, $"channels/{Segment(channelId)}/messages/{Segment(messageId)}?hidetip={hideTip.ToString().ToLowerInvariant()}", cancellationToken: cancellationToken);

    public Task DeleteDirectMessageAsync(string guildId, string messageId, bool hideTip = false, CancellationToken cancellationToken = default)
        => SendEmptyAsync(HttpMethod.Delete, $"dms/{Segment(guildId)}/messages/{Segment(messageId)}?hidetip={hideTip.ToString().ToLowerInvariant()}", cancellationToken: cancellationToken);

    public Task<QQBotMediaUpload> UploadC2CMediaAsync(string userOpenId, QQBotMediaUploadRequest request, CancellationToken cancellationToken = default)
        => UploadMediaAsync($"v2/users/{Segment(userOpenId)}/files", request, cancellationToken);

    public Task<QQBotMediaUpload> UploadGroupMediaAsync(string groupOpenId, QQBotMediaUploadRequest request, CancellationToken cancellationToken = default)
        => UploadMediaAsync($"v2/groups/{Segment(groupOpenId)}/files", request, cancellationToken);

    public Task<QQBotDirectMessageSession> CreateDirectMessageAsync(string recipientId, string sourceGuildId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recipientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceGuildId);
        return SendAsync<QQBotDirectMessageSession>(HttpMethod.Post, "users/@me/dms", new { RecipientId = recipientId, SourceGuildId = sourceGuildId }, cancellationToken);
    }

    public Task AcknowledgeInteractionAsync(string interactionId, int code = 0, CancellationToken cancellationToken = default)
        => SendEmptyAsync(HttpMethod.Put, $"interactions/{Segment(interactionId)}", new { Code = code }, cancellationToken);

    public Task<QQBotGuild> GetGuildAsync(string guildId, CancellationToken cancellationToken = default)
        => SendAsync<QQBotGuild>(HttpMethod.Get, $"guilds/{Segment(guildId)}", cancellationToken: cancellationToken);

    public Task<QQBotChannel> GetChannelAsync(string channelId, CancellationToken cancellationToken = default)
        => SendAsync<QQBotChannel>(HttpMethod.Get, $"channels/{Segment(channelId)}", cancellationToken: cancellationToken);

    public Task<IReadOnlyList<QQBotChannel>> GetGuildChannelsAsync(string guildId, CancellationToken cancellationToken = default)
        => SendAsync<IReadOnlyList<QQBotChannel>>(HttpMethod.Get, $"guilds/{Segment(guildId)}/channels", cancellationToken: cancellationToken);

    public Task<QQBotUploadPrepare> PrepareC2CMediaAsync(string userOpenId, QQBotUploadPrepareRequest request, CancellationToken cancellationToken = default)
        => PrepareMediaAsync($"v2/users/{Segment(userOpenId)}/upload_prepare", request, cancellationToken);

    public Task<QQBotUploadPrepare> PrepareGroupMediaAsync(string groupOpenId, QQBotUploadPrepareRequest request, CancellationToken cancellationToken = default)
        => PrepareMediaAsync($"v2/groups/{Segment(groupOpenId)}/upload_prepare", request, cancellationToken);

    public Task FinishC2CMediaPartAsync(string userOpenId, QQBotUploadPartFinishRequest request, CancellationToken cancellationToken = default)
        => FinishMediaPartAsync($"v2/users/{Segment(userOpenId)}/upload_part_finish", request, cancellationToken);

    public Task FinishGroupMediaPartAsync(string groupOpenId, QQBotUploadPartFinishRequest request, CancellationToken cancellationToken = default)
        => FinishMediaPartAsync($"v2/groups/{Segment(groupOpenId)}/upload_part_finish", request, cancellationToken);

    /// <summary>Fetches a cached credential. Also usable for a separately hosted WebSocket transport.</summary>
    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cached = Volatile.Read(ref _cachedToken);
        if (cached is not null && cached.RefreshAt > _timeProvider.GetUtcNow()) return cached.Value;

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            cached = Volatile.Read(ref _cachedToken);
            if (cached is not null && cached.RefreshAt > _timeProvider.GetUtcNow()) return cached.Value;
            using var request = new HttpRequestMessage(HttpMethod.Post, _tokenEndpointUri)
            {
                Content = JsonContent.Create(new TokenRequest(_appId, _appSecret), options: QQBotJson.Options)
            };
            var requestedAt = _timeProvider.GetUtcNow();
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var bytes = await ReadResponseAsync(response, cancellationToken);
            ThrowForFailure(response, bytes);
            TokenResponse? token;
            try { token = JsonSerializer.Deserialize<TokenResponse>(bytes, QQBotJson.Options); }
            catch (JsonException) { throw new QQBotApiException(response.StatusCode); }
            if (token is null || string.IsNullOrWhiteSpace(token.AccessToken) || token.AccessToken.Length > 16_384
                || token.AccessToken.Any(char.IsWhiteSpace) || token.AccessToken.Any(char.IsControl) || token.ExpiresIn <= 0)
                throw new QQBotApiException(response.StatusCode);
            var lifetime = TimeSpan.FromSeconds(Math.Min(token.ExpiresIn, 86_400));
            var skew = TimeSpan.FromSeconds(Math.Min(_tokenRefreshSkew.TotalSeconds, lifetime.TotalSeconds / 2));
            Volatile.Write(ref _cachedToken, new CachedToken(token.AccessToken, requestedAt + lifetime - skew));
            return token.AccessToken;
        }
        finally { _tokenLock.Release(); }
    }

    /// <summary>Calls an API relative to ApiBaseUri; absolute, network-path, traversal and fragment URLs are rejected.</summary>
    public async Task<T> SendAsync<T>(HttpMethod method, string relativePath, object? body = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(method);
        var uri = ResolveRelativePath(relativePath);
        var token = await GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("QQBot", token);
        if (body is not null) request.Content = JsonContent.Create(body, options: QQBotJson.Options);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var bytes = await ReadResponseAsync(response, cancellationToken);
        try { ThrowForFailure(response, bytes); }
        catch (QQBotApiException error)
        {
            if (error.IsAuthenticationFailure)
            {
                var current = Volatile.Read(ref _cachedToken);
                if (current?.Value == token) Interlocked.CompareExchange(ref _cachedToken, null, current);
            }
            throw;
        }

        if (typeof(T) == typeof(JsonElement) && bytes.Length == 0) return (T)(object)JsonSerializer.SerializeToElement(new { });
        if (bytes.Length == 0) throw new QQBotApiException(response.StatusCode);
        try { return JsonSerializer.Deserialize<T>(bytes, QQBotJson.Options) ?? throw new QQBotApiException(response.StatusCode); }
        catch (JsonException) { throw new QQBotApiException(response.StatusCode); }
    }

    public void Dispose()
    {
        _tokenLock.Dispose();
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    private Task<QQBotMessage> SendMessageAsync(string path, QQBotMessageRequest request, CancellationToken cancellationToken, bool channelMessage = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MessageSequence is <= 0) throw new ArgumentOutOfRangeException(nameof(request.MessageSequence));
        if (!string.IsNullOrEmpty(request.MessageId) && !string.IsNullOrEmpty(request.EventId))
            throw new ArgumentException("Only one reply context (msg_id or event_id) may be used.", nameof(request));
        if (request.IsWakeup is true && (!string.IsNullOrEmpty(request.MessageId) || !string.IsNullOrEmpty(request.EventId)))
            throw new ArgumentException("Wakeup messages cannot carry a reply context.", nameof(request));
        if (channelMessage)
        {
            if (request.Media is not null || request.InputNotify is not null || request.IsWakeup is true)
                throw new ArgumentException("Channels do not accept C2C/group media, typing or wakeup fields; use Image or channel message content.", nameof(request));
            var fields = JsonSerializer.SerializeToElement(request, QQBotJson.Options).EnumerateObject()
                .Where(property => property.Name is not ("msg_type" or "msg_seq" or "media" or "input_notify" or "is_wakeup"))
                .ToDictionary(property => property.Name, property => property.Value);
            return SendAsync<QQBotMessage>(HttpMethod.Post, path, fields, cancellationToken);
        }
        return SendAsync<QQBotMessage>(HttpMethod.Post, path, request, cancellationToken);
    }

    private Task<QQBotMediaUpload> UploadMediaAsync(string path, QQBotMediaUploadRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.FileType is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(request.FileType));
        var sources = new[] { request.Url, request.UploadId, request.FileData }.Count(value => !string.IsNullOrWhiteSpace(value));
        if (sources != 1) throw new ArgumentException("Exactly one media source (URL, upload ID or file data) is required.", nameof(request));
        if (!string.IsNullOrWhiteSpace(request.Url)
            && (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 || (uri.Scheme != "https" && uri.Scheme != "http")))
            throw new ArgumentException("Media URL must be an absolute HTTP(S) URL.", nameof(request));
        if ((!string.IsNullOrWhiteSpace(request.UploadId) || !string.IsNullOrWhiteSpace(request.FileData)) && string.IsNullOrWhiteSpace(request.FileName))
            throw new ArgumentException("A file name is required for uploaded media.", nameof(request));
        return SendAsync<QQBotMediaUpload>(HttpMethod.Post, path, request, cancellationToken);
    }

    private Task<QQBotUploadPrepare> PrepareMediaAsync(string path, QQBotUploadPrepareRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.FileType is < 1 or > 4 || request.FileSize <= 0) throw new ArgumentOutOfRangeException(nameof(request));
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Md5);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Sha1);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Md5First10M);
        return SendAsync<QQBotUploadPrepare>(HttpMethod.Post, path, request, cancellationToken);
    }

    private Task FinishMediaPartAsync(string path, QQBotUploadPartFinishRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.UploadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Md5);
        if (request.PartIndex < 0 || request.BlockSize <= 0) throw new ArgumentOutOfRangeException(nameof(request));
        return SendEmptyAsync(HttpMethod.Post, path, request, cancellationToken);
    }

    private async Task SendEmptyAsync(HttpMethod method, string path, object? body = null, CancellationToken cancellationToken = default)
        => _ = await SendAsync<JsonElement>(method, path, body, cancellationToken);

    private Uri ResolveRelativePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\\') || Uri.TryCreate(path.TrimStart('/'), UriKind.Absolute, out _))
            throw new ArgumentException("Only API-relative paths are accepted.", nameof(path));
        var pathOnly = path.Split('?', 2)[0];
        if (Uri.UnescapeDataString(pathOnly).Split('/').Any(segment => segment is "." or ".."))
            throw new ArgumentException("Path traversal is not accepted.", nameof(path));
        var uri = new Uri(_apiBaseUri, path.TrimStart('/'));
        if (uri.Scheme != _apiBaseUri.Scheme || uri.Host != _apiBaseUri.Host || uri.Port != _apiBaseUri.Port
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || !uri.AbsolutePath.StartsWith(_apiBaseUri.AbsolutePath, StringComparison.Ordinal))
            throw new ArgumentException("Only API-relative paths are accepted.", nameof(path));
        return uri;
    }

    private async Task<byte[]> ReadResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > _maximumResponseBytes) throw new QQBotApiException(response.StatusCode);
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var target = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var length = await source.ReadAsync(buffer, cancellationToken);
            if (length == 0) return target.ToArray();
            if (target.Length + length > _maximumResponseBytes) throw new QQBotApiException(response.StatusCode);
            target.Write(buffer, 0, length);
        }
    }

    private static void ThrowForFailure(HttpResponseMessage response, byte[] bytes)
    {
        long? code = null;
        var malformedCode = false;
        string? traceId = null;
        if (response.Headers.TryGetValues("X-Tps-trace-ID", out var values)) traceId = SafeTrace(values.FirstOrDefault());
        if (bytes.Length > 0)
        {
            try
            {
                using var document = JsonDocument.Parse(bytes);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in new[] { "err_code", "code" })
                    {
                        if (!root.TryGetProperty(key, out var value)) continue;
                        long parsed;
                        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out parsed)) { if (parsed != 0) code = parsed; }
                        else if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out parsed)) { if (parsed != 0) code = parsed; }
                        else malformedCode = true;
                    }
                    if (root.TryGetProperty("trace_id", out var trace) && trace.ValueKind == JsonValueKind.String) traceId = SafeTrace(trace.GetString()) ?? traceId;
                }
            }
            catch (JsonException) { }
        }
        if (!response.IsSuccessStatusCode || code is not null || malformedCode) throw new QQBotApiException(response.StatusCode, code, traceId);
    }

    private static string? SafeTrace(string? value)
        => !string.IsNullOrEmpty(value) && value.Length <= 128 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? value : null;

    private static string Segment(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value is "." or "..") throw new ArgumentException("Invalid resource identifier.", nameof(value));
        return Uri.EscapeDataString(value);
    }

    private sealed record CachedToken(string Value, DateTimeOffset RefreshAt);
    private sealed record TokenRequest([property: JsonPropertyName("appId")] string AppId, [property: JsonPropertyName("clientSecret")] string ClientSecret);
    private sealed class TokenResponse
    {
        public string? AccessToken { get; set; }
        public long ExpiresIn { get; set; }
    }
}
