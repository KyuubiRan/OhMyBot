using Grpc.Core;
using OhMyBot.QQBot;

namespace OhMyBot.QQOfficialGateway;

internal static class QQOfficialErrorLogging
{
    public static string Warning(ILogger logger, string operation, Exception error)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var api = error as QQBotApiException;
        var trace = api?.TraceId;
        if (trace is not null && (trace.Length > 128 || !trace.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            trace = null;
        logger.LogWarning("QQ official {Operation} failed. errorId={ErrorId}, errorType={ErrorType}, httpStatus={HttpStatus}, apiCode={ApiCode}, traceId={TraceId}, grpcStatus={GrpcStatus}, websocketCloseStatus={WebSocketCloseStatus}",
            operation, id, error.GetType().Name, api?.StatusCode is { } status ? (int)status : null,
            api?.ErrorCode, trace, (error as RpcException)?.StatusCode,
            (error as QQBotWebSocketClosedException)?.CloseStatus is { } close ? (int)close : null);
        return id;
    }
}
