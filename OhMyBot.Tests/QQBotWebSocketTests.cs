using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using OhMyBot.QQBot;

namespace OhMyBot.Tests;

[TestClass]
public sealed class QQBotWebSocketTests
{
    [TestMethod]
    public async Task FragmentedHelloIdentifiesWithIntentsAndShardAndHeartbeatsUseAcceptedSequence()
    {
        var socket = new ScriptedSocket();
        var options = Options();
        options.Intents = QQBotIntents.Guilds | QQBotIntents.GroupAndC2C;
        options.ShardId = 1;
        options.ShardCount = 2;
        var received = new ConcurrentQueue<QQBotEvent>();
        await using var run = new RunningTransport([socket], options, (item, _) => { received.Enqueue(item); return Task.CompletedTask; });
        socket.Text("{\"op\":10,\"d\":{\"heartbeat_");
        socket.Text("interval\":10000}}", true);
        using var identify = await socket.SentAsync();
        Assert.AreEqual(2, identify.RootElement.GetProperty("op").GetInt32());
        var data = identify.RootElement.GetProperty("d");
        Assert.AreEqual("QQBot fixture-access-token", data.GetProperty("token").GetString());
        Assert.AreEqual(options.Intents, data.GetProperty("intents").GetInt64());
        CollectionAssert.AreEqual(new[] { 1, 2 }, data.GetProperty("shard").EnumerateArray().Select(value => value.GetInt32()).ToArray());
        await ExpectSequenceAsync(socket, null);
        socket.Ready("first-session", 4);
        await ExpectSequenceAsync(socket, 4);
        Assert.IsTrue(received.Any(item => item.Type == "READY"));
        Assert.AreEqual(1, socket.MaximumConcurrentSends);
    }

    [TestMethod]
    public async Task RejectedDispatchResumesFromPreviousAcceptedSequenceAndCanBeRedelivered()
    {
        var first = new ScriptedSocket();
        var second = new ScriptedSocket();
        var deliveries = 0;
        await using var run = new RunningTransport([first, second], Options(), (item, _) =>
        {
            if (item.Type == "GROUP_AT_MESSAGE_CREATE" && Interlocked.Increment(ref deliveries) == 1)
                throw new InvalidOperationException("fixture queue full");
            return Task.CompletedTask;
        });
        await IdentifyAsync(first);
        first.Ready("resume-session", 1);
        await ExpectSequenceAsync(first, 1);
        first.Event(2, "GROUP_AT_MESSAGE_CREATE", "{\"id\":\"same-message\"}");
        second.Hello();
        using var resume = await second.SentAsync();
        AssertResume(resume, "resume-session", 1);
        second.Event(2, "GROUP_AT_MESSAGE_CREATE", "{\"id\":\"same-message\"}");
        second.Event(3, "RESUMED", "\"\"");
        await ExpectSequenceAsync(second, 3);
        Assert.AreEqual(2, deliveries);
        Assert.IsTrue(run.Errors.Any(error => error.Message == "fixture queue full"));
    }

    [TestMethod]
    public async Task ReconnectOpcodeResumesExistingSession()
    {
        var first = new ScriptedSocket();
        var second = new ScriptedSocket();
        await using var run = new RunningTransport([first, second], Options());
        await IdentifyAsync(first);
        first.Ready("session-seven", 7);
        await ExpectSequenceAsync(first, 7);
        first.Text("{\"op\":7}", true);
        second.Hello();
        using var resume = await second.SentAsync();
        AssertResume(resume, "session-seven", 7);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InvalidSessionHonorsServerResumeFlag(bool resumable)
    {
        var first = new ScriptedSocket();
        var second = new ScriptedSocket();
        await using var run = new RunningTransport([first, second], Options());
        await IdentifyAsync(first);
        first.Ready("old-session", 20);
        await ExpectSequenceAsync(first, 20);
        first.Text($"{{\"op\":9,\"d\":{resumable.ToString().ToLowerInvariant()}}}", true);
        second.Hello();
        using var authenticate = await second.SentAsync();
        if (resumable) AssertResume(authenticate, "old-session", 20);
        else
        {
            Assert.AreEqual(2, authenticate.RootElement.GetProperty("op").GetInt32());
            await ExpectSequenceAsync(second, null);
            second.Ready("new-session", 1);
            await ExpectSequenceAsync(second, 1);
        }
    }

    [TestMethod]
    public async Task HeartbeatAcknowledgementsKeepConnectionAliveAndMissingAckReconnects()
    {
        var first = new ScriptedSocket();
        var second = new ScriptedSocket();
        await using var run = new RunningTransport([first, second], Options());
        first.Hello(60);
        using var identify = await first.SentAsync();
        first.Ready("heartbeat-session", 8);
        for (var i = 0; i < 3; i++)
        {
            using var heartbeat = await first.SentAsync();
            Assert.AreEqual(1, heartbeat.RootElement.GetProperty("op").GetInt32());
            Assert.AreEqual(8L, heartbeat.RootElement.GetProperty("d").GetInt64());
            first.Ack();
        }
        Assert.AreEqual(1, run.ConnectCount);
        using var missed = await first.SentAsync();
        second.Hello();
        using var resume = await second.SentAsync();
        AssertResume(resume, "heartbeat-session", 8);
        Assert.IsTrue(run.Errors.Any(error => error is TimeoutException));
    }

    [TestMethod]
    public async Task SlowAcceptanceDoesNotPreventHeartbeatAcksAndCancellationStopsPromptly()
    {
        var socket = new ScriptedSocket();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var run = new RunningTransport([socket], Options(), async (item, token) =>
        {
            if (item.Type != "MESSAGE_CREATE") return;
            entered.TrySetResult();
            await blocked.Task.WaitAsync(token);
        });
        socket.Hello(60);
        using var identify = await socket.SentAsync();
        socket.Ready("slow-session", 1);
        await ExpectSequenceAsync(socket, 1);
        socket.Event(2, "MESSAGE_CREATE", "{}");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        for (var i = 0; i < 3; i++)
        {
            using var heartbeat = await socket.SentAsync();
            Assert.AreEqual(1L, heartbeat.RootElement.GetProperty("d").GetInt64());
            socket.Ack();
        }
        Assert.AreEqual(1, run.ConnectCount);
        await run.StopAsync();
        Assert.IsTrue(socket.Disposed);
        Assert.AreEqual(WebSocketState.Aborted, socket.State);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HandshakeTimeoutCoversMissingHelloAndMissingReady(bool sendHello)
    {
        var first = new ScriptedSocket();
        var second = new ScriptedSocket();
        var options = Options();
        options.HandshakeTimeout = TimeSpan.FromMilliseconds(120);
        await using var run = new RunningTransport([first, second], options);
        if (sendHello) await IdentifyAsync(first);
        second.Hello();
        using var identify = await second.SentAsync();
        Assert.AreEqual(2, identify.RootElement.GetProperty("op").GetInt32());
        Assert.IsTrue(run.Errors.Any(error => error is TimeoutException));
        Assert.IsTrue(first.Disposed);
    }

    [TestMethod]
    public async Task FragmentedMessageLimitAppliesToWholeMessage()
    {
        var first = new ScriptedSocket();
        var second = new ScriptedSocket();
        var options = Options();
        options.MaximumPayloadBytes = 96;
        await using var run = new RunningTransport([first, second], options);
        await IdentifyAsync(first);
        first.Text(new string('a', 60));
        first.Text(new string('b', 60), true);
        second.Hello();
        using var identify = await second.SentAsync();
        Assert.AreEqual(2, identify.RootElement.GetProperty("op").GetInt32());
        Assert.IsTrue(run.Errors.Any(error => error is InvalidDataException && error.Message.Contains("size limit")));
    }

    [TestMethod]
    public async Task BinaryMessagesAreRejected()
    {
        var first = new ScriptedSocket();
        var second = new ScriptedSocket();
        await using var run = new RunningTransport([first, second], Options());
        await IdentifyAsync(first);
        first.Binary([1, 2, 3]);
        second.Hello();
        using var identify = await second.SentAsync();
        Assert.AreEqual(2, identify.RootElement.GetProperty("op").GetInt32());
        Assert.IsTrue(run.Errors.Any(error => error is InvalidDataException && error.Message.Contains("text messages")));
    }

    [TestMethod]
    public async Task BlockedHeartbeatSendTimesOutAndResumes()
    {
        var first = new ScriptedSocket();
        var second = new ScriptedSocket();
        await using var run = new RunningTransport([first, second], Options());
        first.Hello(60);
        using var identify = await first.SentAsync();
        first.Ready("blocked-send", 1);
        await ExpectSequenceAsync(first, 1);
        first.BlockSends = true;
        second.Hello();
        using var resume = await second.SentAsync();
        AssertResume(resume, "blocked-send", 1);
        Assert.IsTrue(run.Errors.Any(error => error is TimeoutException && error.Message.Contains("send timed out")));
    }

    [TestMethod]
    public async Task GatewayCloseExposesNumericStatusAndKeepsAcceptedResumeState()
    {
        var first = new ScriptedSocket();
        var second = new ScriptedSocket();
        await using var run = new RunningTransport([first, second], Options());
        await IdentifyAsync(first);
        first.Ready("closed-session", 6);
        await ExpectSequenceAsync(first, 6);
        first.Close(4000);
        second.Hello();
        using var resume = await second.SentAsync();
        AssertResume(resume, "closed-session", 6);
        var error = run.Errors.OfType<QQBotWebSocketClosedException>().Single();
        Assert.AreEqual((WebSocketCloseStatus)4000, error.CloseStatus);
        Assert.IsFalse(error.Message.Contains("fixture server description"));
    }

    [TestMethod]
    public async Task ScheduledAndRequestedHeartbeatsSerializeSocketSends()
    {
        var socket = new ScriptedSocket { SendDelay = TimeSpan.FromMilliseconds(20) };
        await using var run = new RunningTransport([socket], Options());
        socket.Hello(75);
        using var identify = await socket.SentAsync();
        socket.Ready("serialized-send", 1);
        await ExpectSequenceAsync(socket, 1);
        for (var i = 0; i < 4; i++) socket.Text("{\"op\":1}", true);
        for (var i = 0; i < 5; i++)
        {
            using var heartbeat = await socket.SentAsync();
            Assert.AreEqual(1, heartbeat.RootElement.GetProperty("op").GetInt32());
            socket.Ack();
        }
        Assert.AreEqual(1, socket.MaximumConcurrentSends);
    }

    [TestMethod]
    public async Task RemoteUnencryptedGatewayIsRejectedBeforeConnecting()
    {
        var connected = false;
        var rejected = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var client = new QQBotWebSocketClient(_ => Task.FromResult(new Uri("ws://example.com/events")),
            _ => Task.FromResult("fixture-token"), Options(), (_, _) => { connected = true; throw new AssertFailedException("Must not connect."); });
        client.ConnectionError += error => rejected.TrySetResult(error);
        var run = client.RunAsync((_, _) => Task.CompletedTask, stop.Token);
        Assert.IsInstanceOfType<ArgumentException>(await rejected.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.IsFalse(connected);
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => run);
    }

    [TestMethod]
    public void ConflictingGuildIntentsAndInvalidShardsAreRejected()
    {
        var options = Options();
        options.Intents = QQBotIntents.GuildMessages | QQBotIntents.PublicGuildMessages;
        Assert.Throws<ArgumentException>(() => NewClient(options));
        options.Intents = QQBotIntents.PublicGuildMessages;
        options.ShardId = options.ShardCount;
        Assert.Throws<ArgumentOutOfRangeException>(() => NewClient(options));
    }

    private static QQBotWebSocketClient NewClient(QQBotWebSocketOptions options) => new(
        _ => Task.FromResult(new Uri("ws://127.0.0.1/qq")), _ => Task.FromResult("fixture-token"), options);

    private static QQBotWebSocketOptions Options() => new()
    {
        ReconnectDelay = TimeSpan.FromMilliseconds(10), MaximumReconnectDelay = TimeSpan.FromMilliseconds(50),
        HandshakeTimeout = TimeSpan.FromSeconds(2)
    };

    private static async Task IdentifyAsync(ScriptedSocket socket)
    {
        socket.Hello();
        using var identify = await socket.SentAsync();
        Assert.AreEqual(2, identify.RootElement.GetProperty("op").GetInt32());
    }

    private static void AssertResume(JsonDocument message, string session, long sequence)
    {
        var root = message.RootElement;
        Assert.AreEqual(6, root.GetProperty("op").GetInt32());
        var data = root.GetProperty("d");
        Assert.AreEqual("QQBot fixture-access-token", data.GetProperty("token").GetString());
        Assert.AreEqual(session, data.GetProperty("session_id").GetString());
        Assert.AreEqual(sequence, data.GetProperty("seq").GetInt64());
    }

    private static async Task ExpectSequenceAsync(ScriptedSocket socket, long? sequence)
    {
        // A server-requested heartbeat provides an observable acceptance boundary without timing sleeps.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            socket.Text("{\"op\":1,\"d\":null}", true);
            using var heartbeat = await socket.SentAsync();
            Assert.AreEqual(1, heartbeat.RootElement.GetProperty("op").GetInt32());
            var data = heartbeat.RootElement.GetProperty("d");
            socket.Ack();
            if (sequence is null ? data.ValueKind == JsonValueKind.Null
                : data.ValueKind == JsonValueKind.Number && data.GetInt64() == sequence) return;
        }
        Assert.Fail("Expected accepted sequence was not observed.");
    }

    private sealed class RunningTransport : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(8));
        private readonly Task _run;
        private int _connects;
        public ConcurrentQueue<Exception> Errors { get; } = new();
        public int ConnectCount => Volatile.Read(ref _connects);

        public RunningTransport(ScriptedSocket[] sockets, QQBotWebSocketOptions options,
            Func<QQBotEvent, CancellationToken, Task>? handler = null)
        {
            var pending = new ConcurrentQueue<ScriptedSocket>(sockets);
            var client = new QQBotWebSocketClient(_ => Task.FromResult(new Uri("ws://127.0.0.1/events")),
                _ => Task.FromResult("fixture-access-token"), options, async (_, token) =>
                {
                    Interlocked.Increment(ref _connects);
                    if (pending.TryDequeue(out var socket)) return socket;
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    throw new InvalidOperationException("Unreachable.");
                });
            client.ConnectionError += Errors.Enqueue;
            _run = client.RunAsync(handler ?? ((_, _) => Task.CompletedTask), _stop.Token);
        }

        public async Task StopAsync()
        {
            await _stop.CancelAsync();
            try { await _run.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            _stop.Dispose();
        }
    }

    private sealed class ScriptedSocket : WebSocket
    {
        private readonly Channel<Frame> _incoming = Channel.CreateUnbounded<Frame>();
        private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>();
        private Frame? _current;
        private int _offset;
        private WebSocketState _state = WebSocketState.Open;
        private int _sending;
        private int _maximumSending;
        private WebSocketCloseStatus? _closeStatus;
        public bool Disposed { get; private set; }
        public bool BlockSends { get; set; }
        public TimeSpan SendDelay { get; set; } = TimeSpan.FromMilliseconds(1);
        public int MaximumConcurrentSends => Volatile.Read(ref _maximumSending);
        public override WebSocketCloseStatus? CloseStatus => _closeStatus;
        public override string? CloseStatusDescription => "fixture server description";
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public void Text(string text, bool end = false) => _incoming.Writer.TryWrite(new(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, end));
        public void Binary(byte[] bytes) => _incoming.Writer.TryWrite(new(bytes, WebSocketMessageType.Binary, true));
        public void Close(int status)
        {
            _closeStatus = (WebSocketCloseStatus)status;
            _incoming.Writer.TryWrite(new([], WebSocketMessageType.Close, true));
        }
        public void Hello(int milliseconds = 10000) => Text($"{{\"op\":10,\"d\":{{\"heartbeat_interval\":{milliseconds}}}}}", true);
        public void Ack() => Text("{\"op\":11}", true);
        public void Ready(string session, long sequence) => Event(sequence, "READY", JsonSerializer.Serialize(new { session_id = session }));
        public void Event(long sequence, string type, string data) => Text($"{{\"op\":0,\"s\":{sequence},\"t\":\"{type}\",\"d\":{data}}}", true);
        public async Task<JsonDocument> SentAsync() => JsonDocument.Parse(await _outgoing.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)));

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            _current ??= await _incoming.Reader.ReadAsync(cancellationToken);
            var count = Math.Min(buffer.Count, _current.Data.Length - _offset);
            _current.Data.AsSpan(_offset, count).CopyTo(buffer.AsSpan());
            _offset += count;
            var complete = _offset == _current.Data.Length;
            var result = new WebSocketReceiveResult(count, _current.Type, complete && _current.End);
            if (complete) { _current = null; _offset = 0; }
            return result;
        }

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var sending = Interlocked.Increment(ref _sending);
            Interlocked.Exchange(ref _maximumSending, Math.Max(sending, _maximumSending));
            try
            {
                Assert.AreEqual(WebSocketMessageType.Text, messageType);
                Assert.IsTrue(endOfMessage);
                await Task.Delay(BlockSends ? Timeout.InfiniteTimeSpan : SendDelay, cancellationToken);
                await _outgoing.Writer.WriteAsync(buffer.ToArray(), cancellationToken);
            }
            finally { Interlocked.Decrement(ref _sending); }
        }

        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() => Disposed = true;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        { _state = WebSocketState.Closed; return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        { _state = WebSocketState.CloseSent; return Task.CompletedTask; }
        private sealed record Frame(byte[] Data, WebSocketMessageType Type, bool End);
    }
}
