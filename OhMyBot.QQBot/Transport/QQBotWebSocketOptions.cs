namespace OhMyBot.QQBot;

public static class QQBotIntents
{
    public const long Guilds = 1L;
    public const long GuildMessages = 1L << 9;
    public const long DirectMessages = 1L << 12;
    public const long GroupAndC2C = 1L << 25;
    public const long Interaction = 1L << 26;
    public const long PublicGuildMessages = 1L << 30;
}

public sealed class QQBotWebSocketOptions
{
    public long Intents { get; set; } = QQBotIntents.Guilds | QQBotIntents.GroupAndC2C | QQBotIntents.PublicGuildMessages;
    public int ShardId { get; set; }
    public int ShardCount { get; set; } = 1;
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaximumReconnectDelay { get; set; } = TimeSpan.FromSeconds(30);
    public int MaximumPayloadBytes { get; set; } = 1024 * 1024;
    public int MaximumPendingEvents { get; set; } = 32;

    internal QQBotWebSocketOptions Snapshot()
    {
        if (Intents < 0) throw new ArgumentOutOfRangeException(nameof(Intents));
        if ((Intents & QQBotIntents.GuildMessages) != 0 && (Intents & QQBotIntents.PublicGuildMessages) != 0)
            throw new ArgumentException("Private and public guild message intents cannot be selected together.", nameof(Intents));
        if (ShardCount < 1) throw new ArgumentOutOfRangeException(nameof(ShardCount));
        if (ShardId < 0 || ShardId >= ShardCount) throw new ArgumentOutOfRangeException(nameof(ShardId));
        if (HandshakeTimeout <= TimeSpan.Zero || HandshakeTimeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(HandshakeTimeout));
        if (ReconnectDelay <= TimeSpan.Zero || ReconnectDelay > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(ReconnectDelay));
        if (MaximumReconnectDelay < ReconnectDelay || MaximumReconnectDelay > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(MaximumReconnectDelay));
        if (MaximumPayloadBytes < 1) throw new ArgumentOutOfRangeException(nameof(MaximumPayloadBytes));
        if (MaximumPendingEvents < 1) throw new ArgumentOutOfRangeException(nameof(MaximumPendingEvents));
        return (QQBotWebSocketOptions)MemberwiseClone();
    }
}
