using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace OhMyBot.QQBot;

/// <summary>QQ's optional event WebSocket transport. A successful handler call acknowledges local acceptance.</summary>
public sealed class QQBotWebSocketClient
{
    private readonly Func<CancellationToken, Task<Uri>> _gatewayProvider;
    private readonly Func<CancellationToken, Task<string>> _tokenProvider;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect;
    private readonly QQBotWebSocketOptions _options;
    private string? _sessionId;
    private long _sequence = -1;
    private int _running;
    private int _authenticated;

    public QQBotWebSocketClient(QQBotClient client, QQBotWebSocketOptions? options = null)
        : this(async token => new Uri((await client.GetGatewayAsync(token)).Url),
            token => client.GetAccessTokenAsync(token), options)
    {
        ArgumentNullException.ThrowIfNull(client);
    }

    /// <summary>The connector must return an open socket and honor cancellation. The transport owns that socket.</summary>
    public QQBotWebSocketClient(Func<CancellationToken, Task<Uri>> gatewayProvider,
        Func<CancellationToken, Task<string>> accessTokenProvider, QQBotWebSocketOptions? options = null,
        Func<Uri, CancellationToken, Task<WebSocket>>? connect = null)
    {
        _gatewayProvider = gatewayProvider ?? throw new ArgumentNullException(nameof(gatewayProvider));
        _tokenProvider = accessTokenProvider ?? throw new ArgumentNullException(nameof(accessTokenProvider));
        _options = (options ?? new QQBotWebSocketOptions()).Snapshot();
        _connect = connect ?? ConnectAsync;
    }

    /// <summary>Raised before a failed connection is retried. Subscriber failures do not stop reconnection.</summary>
    public event Action<Exception>? ConnectionError;

    /// <summary>Runs until cancelled. Events are delivered serially; rejected events retain the last accepted resume sequence.</summary>
    /// <remarks>The acceptance handler must honor its cancellation token. Cancelling the transport stops waiting for
    /// a handler that ignores cancellation, but cannot terminate work started by that handler.</remarks>
    public async Task RunAsync(Func<QQBotEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("This QQ WebSocket client is already running.");
        ClearSession();
        var delay = _options.ReconnectDelay;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Volatile.Write(ref _authenticated, 0);
                try
                {
                    await RunConnectionAsync(handler, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception error)
                {
                    NotifyError(error);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _authenticated) != 0) delay = _options.ReconnectDelay;
                await Task.Delay(delay, cancellationToken);
                delay = TimeSpan.FromTicks(Math.Min(_options.MaximumReconnectDelay.Ticks, delay.Ticks * 2));
            }
        }
        finally
        {
            ClearSession();
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task RunConnectionAsync(Func<QQBotEvent, CancellationToken, Task> handler, CancellationToken token)
    {
        using var handshake = new CancellationTokenSource(_options.HandshakeTimeout);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, handshake.Token);
        var ct = lifetime.Token;
        WebSocket? socket = null;
        using var sendGate = new SemaphoreSlim(1, 1);
        Task[] background = [];
        var clearSession = false;
        try
        {
            var gateway = await _gatewayProvider(ct).WaitAsync(ct);
            ValidateGateway(gateway);
            var accessToken = await _tokenProvider(ct).WaitAsync(ct);
            if (string.IsNullOrWhiteSpace(accessToken)) throw new InvalidOperationException("QQ access token is empty.");
            socket = await _connect(gateway, ct).WaitAsync(ct);
            var hello = await ReceiveAsync(socket, ct);
            if (hello.Op != 10 || hello.Data.ValueKind != JsonValueKind.Object
                || !hello.Data.TryGetProperty("heartbeat_interval", out var intervalValue)
                || intervalValue.ValueKind != JsonValueKind.Number || !intervalValue.TryGetInt32(out var milliseconds)
                || milliseconds <= 0 || milliseconds > 86_400_000)
                throw new InvalidDataException("QQ WebSocket Hello has no valid heartbeat interval.");

            var heartbeat = new HeartbeatState(TimeSpan.FromMilliseconds(milliseconds));
            var session = Volatile.Read(ref _sessionId);
            var sequence = AcceptedSequence;
            if (session is not null && sequence is not null)
                await SendAsync(socket, sendGate, new { op = 6, d = new { token = "QQBot " + accessToken, session_id = session, seq = sequence.Value } }, ct);
            else
                await SendAsync(socket, sendGate, new { op = 2, d = new { token = "QQBot " + accessToken, intents = _options.Intents, shard = new[] { _options.ShardId, _options.ShardCount } } }, ct);

            var events = Channel.CreateBounded<QQBotEvent>(new BoundedChannelOptions(_options.MaximumPendingEvents)
            {
                SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait
            });
            var receive = ReceiveLoopAsync(socket, sendGate, heartbeat, events.Writer, ct);
            var dispatch = DispatchLoopAsync(events.Reader, handler, handshake, ct);
            var heartbeats = HeartbeatLoopAsync(socket, sendGate, heartbeat, ct);
            background = [receive, dispatch, heartbeats];
            var completed = await Task.WhenAny(background);
            await completed;
            if (completed == receive) clearSession = await receive;
        }
        catch (OperationCanceledException) when (handshake.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("QQ WebSocket authentication handshake timed out.");
        }
        finally
        {
            try { await lifetime.CancelAsync(); }
            finally
            {
                socket?.Abort();
                foreach (var task in background)
                {
                    try { await task; }
                    catch (Exception) { /* Observe sibling failures after the initiating task has ended. */ }
                }
                socket?.Dispose();
                if (clearSession) ClearSession();
            }
        }
    }

    private async Task<bool> ReceiveLoopAsync(WebSocket socket, SemaphoreSlim sendGate, HeartbeatState heartbeat,
        ChannelWriter<QQBotEvent> events, CancellationToken token)
    {
        while (true)
        {
            var item = await ReceiveAsync(socket, token);
            switch (item.Op)
            {
                case 0:
                    if (item.Sequence is null or < 0) throw new InvalidDataException("QQ dispatch has no valid sequence.");
                    await events.WriteAsync(item, token);
                    break;
                case 1:
                    await SendHeartbeatAsync(socket, sendGate, heartbeat, token);
                    break;
                case 7:
                    return false;
                case 9:
                    if (item.Data.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new InvalidDataException("QQ Invalid Session is missing its resume flag.");
                    return item.Data.ValueKind == JsonValueKind.False;
                case 11:
                    heartbeat.Acknowledge();
                    break;
                default:
                    throw new InvalidDataException("Unexpected QQ WebSocket opcode.");
            }
        }
    }

    private async Task DispatchLoopAsync(ChannelReader<QQBotEvent> events,
        Func<QQBotEvent, CancellationToken, Task> handler, CancellationTokenSource handshake, CancellationToken token)
    {
        await foreach (var item in events.ReadAllAsync(token))
        {
            string? newSession = null;
            if (item.Type == "READY")
            {
                if (item.Data.ValueKind != JsonValueKind.Object || !item.Data.TryGetProperty("session_id", out var value)
                    || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(newSession = value.GetString()))
                    throw new InvalidDataException("QQ READY is missing its session id.");
            }
            await handler(item, token).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (newSession is not null) Volatile.Write(ref _sessionId, newSession);
            if (item.Sequence!.Value > Interlocked.Read(ref _sequence)) Interlocked.Exchange(ref _sequence, item.Sequence.Value);
            if (item.Type is "READY" or "RESUMED")
            {
                handshake.CancelAfter(Timeout.InfiniteTimeSpan);
                Volatile.Write(ref _authenticated, 1);
            }
        }
    }

    private async Task HeartbeatLoopAsync(WebSocket socket, SemaphoreSlim sendGate, HeartbeatState heartbeat, CancellationToken token)
    {
        while (true)
        {
            await Task.Delay(heartbeat.Interval, token);
            if (heartbeat.HasExpired()) throw new TimeoutException("QQ WebSocket heartbeat acknowledgement timed out.");
            await SendHeartbeatAsync(socket, sendGate, heartbeat, token);
        }
    }

    private async Task SendHeartbeatAsync(WebSocket socket, SemaphoreSlim sendGate, HeartbeatState heartbeat, CancellationToken token)
    {
        heartbeat.Sent();
        // The default serializer deliberately includes d:null before the first accepted dispatch.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(heartbeat.Interval);
        try { await SendAsync(socket, sendGate, new { op = 1, d = AcceptedSequence }, deadline.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("QQ WebSocket heartbeat send timed out."); }
    }

    private static async Task SendAsync(WebSocket socket, SemaphoreSlim gate, object payload, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await gate.WaitAsync(token);
        try { await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token); }
        finally { gate.Release(); }
    }

    private async Task<QQBotEvent> ReceiveAsync(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[Math.Min(8192, _options.MaximumPayloadBytes)];
        using var message = new MemoryStream();
        while (true)
        {
            var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
            if (received.MessageType == WebSocketMessageType.Close)
                throw new QQBotWebSocketClosedException(socket.CloseStatus);
            if (received.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("QQ WebSocket requires text messages.");
            if (received.Count > _options.MaximumPayloadBytes - message.Length)
                throw new InvalidDataException("QQ WebSocket message exceeds the configured size limit.");
            message.Write(buffer, 0, received.Count);
            if (received.EndOfMessage)
            {
                var payload = message.GetBuffer().AsMemory(0, (int)message.Length);
                using var document = JsonDocument.Parse(payload);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("op", out var opcode)
                    || opcode.ValueKind != JsonValueKind.Number || !opcode.TryGetInt32(out var code))
                    throw new InvalidDataException("Invalid QQ WebSocket envelope.");
                // QQ's documented heartbeat ACK is just {"op":11}; control frames need not include d.
                return code == 0 ? QQBotEvent.Parse(payload)
                    : root.Deserialize<QQBotEvent>(QQBotJson.Options) ?? throw new InvalidDataException("Invalid QQ WebSocket envelope.");
            }
        }
    }

    private long? AcceptedSequence => Interlocked.Read(ref _sequence) is var value && value >= 0 ? value : null;

    private void ClearSession()
    {
        Volatile.Write(ref _sessionId, null);
        Interlocked.Exchange(ref _sequence, -1);
    }

    private static void ValidateGateway(Uri gateway)
    {
        if (!gateway.IsAbsoluteUri || !string.IsNullOrEmpty(gateway.UserInfo) || !string.IsNullOrEmpty(gateway.Fragment)
            || (gateway.Scheme != "wss" && !(gateway.Scheme == "ws" && gateway.IsLoopback)))
            throw new ArgumentException("QQ gateway must use wss; ws is allowed only for loopback connections.");
    }

    private static async Task<WebSocket> ConnectAsync(Uri gateway, CancellationToken token)
    {
        var socket = new ClientWebSocket();
        socket.Options.Proxy = HttpClient.DefaultProxy;
        socket.Options.KeepAliveInterval = TimeSpan.Zero;
        try { await socket.ConnectAsync(gateway, token); return socket; }
        catch { socket.Dispose(); throw; }
    }

    private void NotifyError(Exception error)
    {
        if (ConnectionError is not { } subscribers) return;
        foreach (Action<Exception> subscriber in subscribers.GetInvocationList())
        {
            try { subscriber(error); }
            catch (Exception) { /* A diagnostics subscriber cannot terminate the transport. */ }
        }
    }

    private sealed class HeartbeatState(TimeSpan interval)
    {
        private readonly object _lock = new();
        private long? _pendingSince;
        public TimeSpan Interval { get; } = interval;
        public void Sent() { lock (_lock) _pendingSince ??= Stopwatch.GetTimestamp(); }
        public void Acknowledge() { lock (_lock) _pendingSince = null; }
        public bool HasExpired()
        {
            lock (_lock) return _pendingSince is { } sent && Stopwatch.GetElapsedTime(sent) >= Interval;
        }
    }
}
