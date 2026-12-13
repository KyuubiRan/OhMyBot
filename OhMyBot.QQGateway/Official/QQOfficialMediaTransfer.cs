using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using OhMyBot.Contracts;
using OhMyBot.Contracts.Grpc;
using OhMyBot.QQBot;

namespace OhMyBot.QQOfficialGateway;

/// <summary>Transfers explicitly requested media using a separate, unauthenticated HTTP client.</summary>
public sealed class QQOfficialMediaTransfer
{
    // Kept below the documented 5 MB direct-upload limit even after Base64 expansion.
    private const int DirectUploadBytes = 3 * 1024 * 1024;
    private const int FirstMd5Bytes = 10_002_432;
    private readonly QQBotClient _client;
    private readonly HttpClient _http;
    private readonly int _maximumBytes;
    private readonly TimeSpan _timeout;
    private readonly string[] _downloadHosts;
    private readonly string[] _uploadHosts;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;

    /// <remarks>The caller owns mediaHttpClient, which must disable redirects, cookies and credentials.
    /// CreateHttpClient supplies these settings and retains the machine's proxy configuration.</remarks>
    public QQOfficialMediaTransfer(QQBotClient client, HttpClient mediaHttpClient, QQOfficialMediaOptions? options = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolveHost = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(mediaHttpClient);
        if (mediaHttpClient.DefaultRequestHeaders.Any())
            throw new ArgumentException("The media HTTP client must have no default request headers.", nameof(mediaHttpClient));
        options ??= new QQOfficialMediaOptions();
        if (options.MaximumContentBytes is < 1 or > CommandMediaLimits.MaxContentBytes
            || options.TransferTimeout <= TimeSpan.Zero || options.TransferTimeout > TimeSpan.FromMinutes(10))
            throw new ArgumentException("Media transfer limits are invalid.", nameof(options));
        _client = client;
        _http = mediaHttpClient;
        _maximumBytes = options.MaximumContentBytes;
        _timeout = options.TransferTimeout;
        _downloadHosts = NormalizeHosts(options.AllowedDownloadHosts);
        _uploadHosts = NormalizeHosts(options.AllowedUploadHosts);
        _resolve = resolveHost ?? ((host, token) => Dns.GetHostAddressesAsync(host, token));
    }

    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, Credentials = null,
        ConnectTimeout = TimeSpan.FromSeconds(15), MaxConnectionsPerServer = 4,
        ConnectCallback = ConnectMediaAsync
    });

    private static async ValueTask<Stream> ConnectMediaAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var target = context.InitialRequestMessage.RequestUri!;
        // The handler selects an environment/system proxy before invoking this callback. A configured proxy
        // may intentionally be local; origin connections still resolve once and pin the validated address.
        var viaProxy = !context.DnsEndPoint.Host.Equals(target.DnsSafeHost, StringComparison.OrdinalIgnoreCase)
            || context.DnsEndPoint.Port != target.Port;
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token);
        if (!viaProxy && (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address))))
            throw new QQOfficialMediaException("MediaUrlRejected", "媒体地址解析到了不允许的网络地址。");
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("QQ media service could not be reached.");
    }

    public async Task<CommandMedia?> DownloadAsync(IReadOnlyList<QQBotAttachment>? attachments, CancellationToken cancellationToken = default)
    {
        if (attachments is null) return null;
        var candidate = attachments.FirstOrDefault(item => ResolveInputContentType(item.ContentType, item.Filename) is not null);
        if (candidate is null) return null;
        if (candidate.Size is < 0 || candidate.Size > _maximumBytes) throw TooLarge();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        var token = deadline.Token;
        var uri = await ValidateUriAsync(candidate.Url, _downloadHosts, token);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if ((int)response.StatusCode is >= 300 and < 400)
            throw new QQOfficialMediaException("MediaRedirectRejected", "媒体地址发生跳转，无法安全读取，请重新上传附件。");
        if (!response.IsSuccessStatusCode)
            throw new QQOfficialMediaException("MediaDownloadFailed", "媒体读取失败，请重新上传附件后再试。");
        if (response.Content.Headers.ContentLength > _maximumBytes) throw TooLarge();
        var headerType = response.Content.Headers.ContentType?.MediaType;
        var type = ResolveInputContentType(headerType is null or "application/octet-stream" ? candidate.ContentType : headerType, candidate.Filename);
        if (type is null) throw new QQOfficialMediaException("MediaTypeUnsupported", "此附件不是支持的图片、GIF 或视频。");
        await using var source = await response.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await source.ReadAsync(buffer, token);
            if (read == 0) break;
            if (output.Length + read > _maximumBytes) throw TooLarge();
            output.Write(buffer, 0, read);
        }
        if (output.Length == 0) throw new QQOfficialMediaException("MediaEmpty", "媒体附件为空，请重新上传。");
        return new CommandMedia
        {
            FileName = SafeFileName(candidate.Filename, type), ContentType = type,
            Content = ByteString.CopyFrom(output.GetBuffer(), 0, (int)output.Length),
            Width = Math.Max(0, candidate.Width ?? 0), Height = Math.Max(0, candidate.Height ?? 0),
            Kind = type == "image/gif" ? CommandMediaKind.Animation
                : type.StartsWith("image/", StringComparison.Ordinal) ? CommandMediaKind.Photo
                : type.StartsWith("video/", StringComparison.Ordinal) ? CommandMediaKind.Video : CommandMediaKind.Document
        };
    }

    /// <summary>Checks local attachment constraints before a sender reserves quota or posts any message.</summary>
    public void ValidateAttachment(string kind, QqAttachment attachment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(attachment);
        if (attachment.Content.IsEmpty || attachment.Content.Length > _maximumBytes) throw TooLarge();
        var type = ResolveContentType(attachment.ContentType, attachment.FileName) ?? attachment.ContentType;
        if (kind.Equals("DirectMessage", StringComparison.OrdinalIgnoreCase) || kind.Equals("dms", StringComparison.OrdinalIgnoreCase))
            throw new QQOfficialMediaException("DirectMessageMediaUnsupported", "QQ 官方频道私信暂不支持本地附件发送，请改用 QQ 单聊或群聊接收转换结果。");
        if (kind.Equals("Channel", StringComparison.OrdinalIgnoreCase) && !IsNativeImage(type))
            throw new QQOfficialMediaException("ChannelFileUnsupported", "QQ 官方频道只支持常见图片附件；此格式请改用 QQ 单聊或群聊接收转换结果。");
        if (!kind.Equals("Channel", StringComparison.OrdinalIgnoreCase) && !kind.Equals("Group", StringComparison.OrdinalIgnoreCase)
            && !kind.Equals("User", StringComparison.OrdinalIgnoreCase) && !kind.Equals("c2c", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentOutOfRangeException(nameof(kind));
    }

    public async Task<QQBotMessage> SendAsync(string kind, string targetId, QQBotMessageRequest request,
        QqAttachment attachment, CancellationToken cancellationToken = default)
    {
        ValidateAttachment(kind, attachment);
        ArgumentNullException.ThrowIfNull(request);
        var type = ResolveContentType(attachment.ContentType, attachment.FileName) ?? attachment.ContentType;
        var fileName = SafeFileName(attachment.FileName, type);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        var token = deadline.Token;
        var content = attachment.Content.Memory;
        if (kind.Equals("Channel", StringComparison.OrdinalIgnoreCase))
            return await _client.SendChannelImageAsync(targetId, request, fileName, type, content, token);
        var group = kind.Equals("Group", StringComparison.OrdinalIgnoreCase);
        var fileType = IsNativeImage(type) ? 1
            : type.Equals("video/mp4", StringComparison.OrdinalIgnoreCase) ? 2 : 4;
        var media = await UploadAsync(group, targetId, fileName, fileType, content, token);
        if (string.IsNullOrWhiteSpace(media.FileInfo)) throw new QQOfficialMediaException("MediaUploadFailed", "媒体上传未返回文件信息，请稍后重新执行命令。");
        var send = JsonSerializer.Deserialize<QQBotMessageRequest>(JsonSerializer.SerializeToUtf8Bytes(request, QQBotJson.Options), QQBotJson.Options)!;
        send.MessageType = 7;
        send.Media = new QQBotMediaInfo { FileInfo = media.FileInfo };
        return group ? await _client.SendGroupMessageAsync(targetId, send, token) : await _client.SendC2CMessageAsync(targetId, send, token);
    }

    private async Task<QQBotMediaUpload> UploadAsync(bool group, string targetId, string fileName, int fileType,
        ReadOnlyMemory<byte> content, CancellationToken token)
    {
        var upload = new QQBotMediaUploadRequest { FileName = fileName, FileType = fileType, SrvSendMsg = false };
        if (content.Length <= DirectUploadBytes) upload.FileData = Convert.ToBase64String(content.Span);
        else
        {
            var prepare = new QQBotUploadPrepareRequest
            {
                FileName = fileName, FileType = fileType, FileSize = content.Length,
                Md5 = Hex(MD5.HashData(content.Span)), Sha1 = Hex(SHA1.HashData(content.Span)),
                Md5First10M = Hex(MD5.HashData(content.Span[..Math.Min(FirstMd5Bytes, content.Length)]))
            };
            var plan = group ? await _client.PrepareGroupMediaAsync(targetId, prepare, token)
                : await _client.PrepareC2CMediaAsync(targetId, prepare, token);
            var parts = plan.Parts.OrderBy(item => item.Index).ToArray();
            if (string.IsNullOrWhiteSpace(plan.UploadId) || plan.BlockSize <= 0 || parts.Length == 0
                || parts.Length > 1024 || parts.Where((part, index) => part.Index != index || part.BlockSize <= 0).Any()
                || parts.Sum(part => part.BlockSize) != content.Length)
                throw new QQOfficialMediaException("MediaUploadPlanInvalid", "媒体上传分片信息无效，请稍后重试。");
            var offset = 0;
            foreach (var part in parts)
            {
                if (part.BlockSize > content.Length - offset)
                    throw new QQOfficialMediaException("MediaUploadPlanInvalid", "媒体上传分片信息无效，请稍后重试。");
                var uri = await ValidateUriAsync(part.PresignedUrl, _uploadHosts, token);
                var block = content.Slice(offset, (int)part.BlockSize);
                using var request = new HttpRequestMessage(HttpMethod.Put, uri) { Content = new ReadOnlyMemoryContent(block) };
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (!response.IsSuccessStatusCode)
                    throw new QQOfficialMediaException("MediaUploadFailed", "媒体分片上传失败，请稍后重新执行命令。");
                var finish = new QQBotUploadPartFinishRequest
                {
                    UploadId = plan.UploadId, PartIndex = part.Index, BlockSize = block.Length, Md5 = Hex(MD5.HashData(block.Span))
                };
                if (group) await _client.FinishGroupMediaPartAsync(targetId, finish, token);
                else await _client.FinishC2CMediaPartAsync(targetId, finish, token);
                offset += block.Length;
            }
            upload.UploadId = plan.UploadId;
        }
        return group ? await _client.UploadGroupMediaAsync(targetId, upload, token) : await _client.UploadC2CMediaAsync(targetId, upload, token);
    }

    private async Task<Uri> ValidateUriAsync(string? value, string[] hosts, CancellationToken token)
    {
        if (value?.StartsWith("//", StringComparison.Ordinal) == true) value = "https:" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Port != 443
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || Uri.CheckHostName(uri.Host) != UriHostNameType.Dns
            || !hosts.Any(host => uri.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase)
                || uri.IdnHost.EndsWith("." + host, StringComparison.OrdinalIgnoreCase)))
            throw new QQOfficialMediaException("MediaUrlRejected", "媒体地址不在允许的 QQ 媒体服务范围内，请重新上传附件。");
        var addresses = await _resolve(uri.DnsSafeHost, token);
        if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address)))
            throw new QQOfficialMediaException("MediaUrlRejected", "媒体地址解析到了不允许的网络地址。");
        return uri;
    }

    private static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return false;
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 16) return (bytes[0] & 0xfe) != 0xfc;
        return bytes[0] is not (0 or 10 or 127) && bytes[0] < 224
            && !(bytes[0] == 169 && bytes[1] == 254) && !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            && !(bytes[0] == 192 && bytes[1] is 168 or 0) && !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127)
            && !(bytes[0] == 198 && bytes[1] is 18 or 19);
    }

    private static string[] NormalizeHosts(string[] hosts)
    {
        if (hosts is null || hosts.Length == 0 || hosts.Any(host => Uri.CheckHostName(host) != UriHostNameType.Dns || host.Contains('*')))
            throw new ArgumentException("Media host allowlists must contain DNS names.");
        return hosts.Select(host => host.ToLowerInvariant()).Distinct().ToArray();
    }

    private static string? ResolveContentType(string? value, string? fileName)
    {
        var type = value?.Split(';')[0].Trim().ToLowerInvariant();
        if (type is null or "" or "application/octet-stream")
            type = Path.GetExtension(fileName)?.ToLowerInvariant() switch
            {
                ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp",
                ".mp4" or ".m4v" => "video/mp4", ".webm" => "video/webm", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska", _ => null
            };
        return type is "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "video/mp4" or "video/webm"
            or "video/quicktime" or "video/x-matroska" ? type : null;
    }

    private static string? ResolveInputContentType(string? value, string? fileName)
    {
        if (ResolveContentType(value, fileName) is { } supported) return supported;
        var type = value?.Split(';')[0].Trim().ToLowerInvariant();
        if (type is null or "" or "application/octet-stream")
            type = Path.GetExtension(fileName)?.ToLowerInvariant() switch
            {
                ".bmp" => "image/bmp", ".ico" => "image/vnd.microsoft.icon", ".tif" or ".tiff" => "image/tiff",
                ".avif" => "image/avif", ".heic" => "image/heic", ".heif" => "image/heif", ".apng" => "image/apng", _ => null
            };
        // FFmpeg can decode these input containers, even when QQ cannot send them as native images.
        // Keep this allowlist separate from the established output media classification.
        return type is "image/bmp" or "image/x-ms-bmp" or "image/x-icon" or "image/vnd.microsoft.icon"
            or "image/tiff" or "image/x-tiff" or "image/avif" or "image/heic" or "image/heif" or "image/apng" ? type : null;
    }

    private static bool IsNativeImage(string contentType)
        => contentType.ToLowerInvariant() is "image/jpeg" or "image/png" or "image/gif" or "image/webp" or "image/bmp";

    private static string SafeFileName(string? value, string contentType)
    {
        var name = Path.GetFileName((value ?? string.Empty).Replace('\\', '/'));
        name = new string(name.Where(character => !char.IsControl(character) && character != '"').ToArray());
        if (name.Length > 180) name = name[^180..];
        return string.IsNullOrWhiteSpace(name) || name is "." or ".." ? "media" + (contentType switch
        {
            "image/png" => ".png", "image/jpeg" => ".jpg", "image/gif" => ".gif", "image/webp" => ".webp", "video/mp4" => ".mp4", "video/webm" => ".webm", _ => ".bin"
        }) : name;
    }

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
    private static QQOfficialMediaException TooLarge() => new("MediaSizeInvalid", "媒体文件为空或超过网关允许的大小，请压缩后重试。");
}
