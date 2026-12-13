namespace OhMyBot.QQOfficialGateway;

/// <summary>同一源消息的并行片段共享序号与回复额度；不回收结果不明的发送所占额度。</summary>
public sealed class QQOfficialReplyBudget(TimeProvider timeProvider)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<(string Chat, string Message), Entry> _entries = [];
    private const int Capacity = 10_000;

    public bool TryReserve(string chatId, string messageId, int count, int limit, out int firstSequence, int reserveForLater = 0)
    {
        firstSequence = 0;
        if (count <= 0 || reserveForLater < 0 || count + reserveForLater > limit) return false;
        lock (_lock)
        {
            var now = timeProvider.GetUtcNow();
            foreach (var expired in _entries.Where(item => item.Value.Expires <= now).Select(item => item.Key).ToArray())
                _entries.Remove(expired);
            var key = (chatId, messageId);
            if (!_entries.TryGetValue(key, out var entry))
            {
                // 不淘汰仍有效的预算，否则旧消息重试可能重新从msg_seq=1开始。
                if (_entries.Count >= Capacity) return false;
                entry = new Entry(0, now + TimeSpan.FromHours(2));
            }
            if (entry.Used + count + reserveForLater > limit) return false;
            firstSequence = entry.Used + 1;
            _entries[key] = entry with { Used = entry.Used + count };
            return true;
        }
    }

    private sealed record Entry(int Used, DateTimeOffset Expires);
}
