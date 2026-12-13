using System.Globalization;
using System.Text;
using System.Text.Json;

namespace OhMyBot.QQBot;

public sealed class QQBotWebhookOptions
{
    public TimeSpan SignatureTolerance { get; set; } = TimeSpan.FromMinutes(5);
    public int MaximumBodyBytes { get; set; } = 1024 * 1024;
}

public sealed record QQBotWebhookResult(int StatusCode, string ResponseBody, QQBotEvent? Event = null);

/// <summary>Authenticates callback bytes and creates protocol responses; it does not dispatch application work.</summary>
public sealed class QQBotWebhookProcessor
{
    private readonly string _appId;
    private readonly QQBotSignature _signature;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _tolerance;
    private readonly int _maximumBodyBytes;

    public QQBotWebhookProcessor(string appId, string appSecret, TimeProvider? timeProvider = null, QQBotWebhookOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        options ??= new QQBotWebhookOptions();
        if (options.SignatureTolerance <= TimeSpan.Zero || options.SignatureTolerance > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(options.SignatureTolerance));
        if (options.MaximumBodyBytes is < 1 or > 64 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(options.MaximumBodyBytes));
        _appId = appId;
        _signature = new QQBotSignature(appSecret);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _tolerance = options.SignatureTolerance;
        _maximumBodyBytes = options.MaximumBodyBytes;
    }

    public QQBotWebhookResult Process(ReadOnlyMemory<byte> body, string? appIdHeader, string? timestampHeader, string? signatureHeader)
    {
        if (body.Length > _maximumBodyBytes) return Error(413);
        if (!string.Equals(appIdHeader, _appId, StringComparison.Ordinal)) return Error(401);
        var hasSignatureHeader = !string.IsNullOrEmpty(timestampHeader) || !string.IsNullOrEmpty(signatureHeader);
        var authenticated = hasSignatureHeader && IsFresh(timestampHeader)
            && _signature.Verify(timestampHeader!, body.Span, signatureHeader);
        if (hasSignatureHeader && !authenticated) return Error(401);

        QQBotEvent envelope;
        try { envelope = QQBotEvent.Parse(body); }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return Error(400);
        }

        if (envelope.Op == 13) return Challenge(envelope.Data);
        if (!authenticated) return Error(401);
        if (envelope.Op != 0) return Error(400);
        return new QQBotWebhookResult(200, "{\"op\":12,\"d\":0}", envelope);
    }

    private QQBotWebhookResult Challenge(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("plain_token", out var token)
            || token.ValueKind != JsonValueKind.String || !data.TryGetProperty("event_ts", out var timestamp)
            || timestamp.ValueKind != JsonValueKind.String || !IsFresh(timestamp.GetString())) return Error(400);
        var plainToken = token.GetString()!;
        // QQ's unsigned address-validation callback must never become an oracle for signing dispatch JSON.
        // A real dispatch body is an object; reject object/array prefixes and control characters in challenges.
        var trimmed = plainToken.AsSpan().TrimStart();
        if (plainToken.Length > 1024 || trimmed.IsEmpty || trimmed[0] is '{' or '[' || plainToken.Any(char.IsControl)) return Error(400);
        var signature = _signature.Sign(timestamp.GetString()!, Encoding.UTF8.GetBytes(plainToken));
        return new QQBotWebhookResult(200, JsonSerializer.Serialize(new { PlainToken = plainToken, Signature = signature }, QQBotJson.Options));
    }

    private bool IsFresh(string? value)
    {
        if (value is null || value.Length > 20 || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return false;
        try { return (_timeProvider.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(seconds)).Duration() <= _tolerance; }
        catch (ArgumentOutOfRangeException) { return false; }
    }

    private static QQBotWebhookResult Error(int statusCode) => new(statusCode, "{\"error\":\"invalid_callback\"}");
}
