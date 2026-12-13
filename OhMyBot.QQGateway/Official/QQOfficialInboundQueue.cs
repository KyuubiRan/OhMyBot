using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using OhMyBot.QQBot;

namespace OhMyBot.QQOfficialGateway;

public enum QQOfficialEnqueueResult { Accepted, Duplicate, Unavailable }

public sealed class QQOfficialInboundQueue(QQOfficialGatewayOptions options, TimeProvider timeProvider,
    QQOfficialReferenceCache? references = null)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    // 各分区只由一个worker读取，受理顺序在同会话内保持；_pending全局限制总队列容量。
    private readonly Channel<QQBotEvent>[] _partitions = Enumerable.Range(0, options.MaxConcurrentMessages)
        .Select(_ => Channel.CreateUnbounded<QQBotEvent>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false }))
        .ToArray();
    private int _pending;
    private bool _completed;

    public int PartitionCount => _partitions.Length;

    public async IAsyncEnumerable<QQBotEvent> ReadPartitionAsync(int partition,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var evt in _partitions[partition].Reader.ReadAllAsync(cancellationToken))
        {
            lock (_lock) _pending--;
            yield return evt;
        }
    }

    public bool TryRead(out QQBotEvent evt)
    {
        lock (_lock)
        {
            foreach (var partition in _partitions)
            {
                if (!partition.Reader.TryRead(out evt!)) continue;
                _pending--;
                return true;
            }
            evt = null!;
            return false;
        }
    }

    public QQOfficialEnqueueResult TryEnqueue(QQBotEvent evt)
    {
        if (!QQOfficialMessageMapper.IsMessageEvent(evt.Type)
            && !QQOfficialInteraction.TryMap(evt, options, references, out _)) return QQOfficialEnqueueResult.Accepted;
        var key = EventKey(evt);
        lock (_lock)
        {
            if (_completed) return QQOfficialEnqueueResult.Unavailable;
            var now = timeProvider.GetUtcNow();
            if (_seen.TryGetValue(key, out var expiry) && expiry > now) return QQOfficialEnqueueResult.Duplicate;
            if (_pending >= options.QueueCapacity) return QQOfficialEnqueueResult.Unavailable;
            var partition = (StringComparer.Ordinal.GetHashCode(ConversationKey(evt)) & int.MaxValue) % _partitions.Length;
            if (!_partitions[partition].Writer.TryWrite(evt)) return QQOfficialEnqueueResult.Unavailable;
            _pending++;
            foreach (var expired in _seen.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray()) _seen.Remove(expired);
            if (_seen.Count >= options.MaxDeduplicationEntries) _seen.Remove(_seen.MinBy(pair => pair.Value).Key);
            _seen[key] = now + options.DeduplicationTtl;
            return QQOfficialEnqueueResult.Accepted;
        }
    }

    public void Complete()
    {
        lock (_lock)
        {
            _completed = true;
            foreach (var partition in _partitions) partition.Writer.TryComplete();
        }
    }

    private static string EventKey(QQBotEvent evt)
    {
        if (evt.Data.ValueKind == JsonValueKind.Object && evt.Data.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.String)
        {
            var index = evt.Type != "INTERACTION_CREATE" && evt.Data.TryGetProperty("message_scene", out var scene)
                ? QQOfficialMessageScene.GetValue(scene, "msg_idx") : null;
            return $"{evt.Type}\0{id.GetString()}\0{index}";
        }
        var raw = evt.Data.ValueKind == JsonValueKind.Undefined ? string.Empty : evt.Data.GetRawText();
        return evt.Type + ":" + (evt.Id ?? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))));
    }

    private string ConversationKey(QQBotEvent evt)
    {
        if (QQOfficialInteraction.TryMap(evt, options, references, out var interaction))
            return interaction.Target.Kind switch
            {
                QQOfficialTargetKind.User => "user:" + interaction.Target.Id,
                QQOfficialTargetKind.Group => "group_openid:" + interaction.Target.Id,
                QQOfficialTargetKind.Channel => "channel_id:" + interaction.Target.Id,
                QQOfficialTargetKind.DirectMessage => "guild_id:" + interaction.Target.Id,
                _ => string.Empty
            };
        if (evt.Data.ValueKind != JsonValueKind.Object) return evt.Type ?? string.Empty;
        var property = evt.Type switch
        {
            "GROUP_MESSAGE_CREATE" or "GROUP_AT_MESSAGE_CREATE" => "group_openid",
            "AT_MESSAGE_CREATE" or "MESSAGE_CREATE" => "channel_id",
            "DIRECT_MESSAGE_CREATE" => "guild_id",
            _ => null
        };
        if (property is not null && evt.Data.TryGetProperty(property, out var id) && id.ValueKind == JsonValueKind.String)
            return property + ":" + id.GetString();
        if (evt.Data.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in new[] { "user_openid", "id" })
                if (author.TryGetProperty(field, out var user) && user.ValueKind == JsonValueKind.String) return "user:" + user.GetString();
        }
        return evt.Type ?? string.Empty;
    }
}
