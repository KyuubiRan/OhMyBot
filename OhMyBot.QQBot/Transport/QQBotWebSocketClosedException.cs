using System.Net.WebSockets;

namespace OhMyBot.QQBot;

/// <summary>Reports the numeric gateway close status without retaining a potentially sensitive server reason.</summary>
public sealed class QQBotWebSocketClosedException(WebSocketCloseStatus? closeStatus)
    : IOException("QQ WebSocket connection was closed by the gateway.")
{
    public WebSocketCloseStatus? CloseStatus { get; } = closeStatus;
}
