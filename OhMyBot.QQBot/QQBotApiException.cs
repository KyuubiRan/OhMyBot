using System.Net;

namespace OhMyBot.QQBot;

public sealed class QQBotApiException : HttpRequestException
{
    public long? ErrorCode { get; }
    public string? TraceId { get; }
    public bool IsAuthenticationFailure => StatusCode == HttpStatusCode.Unauthorized || ErrorCode is 11241 or 11243;

    public QQBotApiException(HttpStatusCode statusCode, long? errorCode = null, string? traceId = null)
        : base($"QQ Bot API request failed (HTTP {(int)statusCode}, code {errorCode?.ToString() ?? "unknown"}).", null, statusCode)
    {
        ErrorCode = errorCode;
        TraceId = traceId;
    }
}
