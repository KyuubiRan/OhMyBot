using System.Net.Http.Headers;
using System.Text.Json;

namespace OhMyBot.QQBot;

public sealed partial class QQBotClient
{
    /// <summary>Sends a local image with the channel API's documented file_image multipart field.</summary>
    public Task<QQBotMessage> SendChannelImageAsync(string channelId, QQBotMessageRequest request,
        string fileName, string contentType, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
        => SendImageAsync($"channels/{Segment(channelId)}/messages", request, fileName, contentType, content, cancellationToken);

    private async Task<QQBotMessage> SendImageAsync(string path, QQBotMessageRequest message,
        string fileName, string contentType, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (fileName.Any(char.IsControl) || fileName.Contains('/') || fileName.Contains('\\'))
            throw new ArgumentException("An image file name must be a simple file name.", nameof(fileName));
        if (content.IsEmpty) throw new ArgumentException("Image content is empty.", nameof(content));
        if (!MediaTypeHeaderValue.TryParse(contentType, out var mediaType)
            || mediaType.MediaType is not { } mime || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("An image content type is required.", nameof(contentType));
        if (message.Media is not null || message.InputNotify is not null || message.IsWakeup is true || message.Image is not null)
            throw new ArgumentException("Channel multipart images cannot carry group media, typing, wakeup or image URL fields.", nameof(message));
        if (!string.IsNullOrEmpty(message.MessageId) && !string.IsNullOrEmpty(message.EventId))
            throw new ArgumentException("Only one reply context (msg_id or event_id) may be used.", nameof(message));

        using var form = new MultipartFormDataContent();
        foreach (var field in JsonSerializer.SerializeToElement(message, QQBotJson.Options).EnumerateObject())
        {
            if (field.Name is "msg_type" or "msg_seq" or "media" or "input_notify" or "is_wakeup" or "image") continue;
            var value = field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString()! : field.Value.GetRawText();
            form.Add(new StringContent(value), field.Name);
        }
        var image = new ReadOnlyMemoryContent(content);
        image.Headers.ContentType = mediaType;
        form.Add(image, "file_image", fileName);

        var token = await GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, ResolveRelativePath(path)) { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("QQBot", token);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var bytes = await ReadResponseAsync(response, cancellationToken);
        try { ThrowForFailure(response, bytes); }
        catch (QQBotApiException error)
        {
            if (error.IsAuthenticationFailure)
            {
                var cached = Volatile.Read(ref _cachedToken);
                if (cached?.Value == token) Interlocked.CompareExchange(ref _cachedToken, null, cached);
            }
            throw;
        }
        try { return JsonSerializer.Deserialize<QQBotMessage>(bytes, QQBotJson.Options) ?? throw new QQBotApiException(response.StatusCode); }
        catch (JsonException) { throw new QQBotApiException(response.StatusCode); }
    }
}
