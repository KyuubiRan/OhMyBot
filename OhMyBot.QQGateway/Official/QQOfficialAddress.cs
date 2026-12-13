namespace OhMyBot.QQOfficialGateway;

public enum QQOfficialTargetKind { User, Group, Channel, DirectMessage }

public sealed record QQOfficialAddress(QQOfficialTargetKind Kind, string Id)
{
    public string ToScopedId(string appId) => Scope(appId, Kind switch
    {
        QQOfficialTargetKind.User => "user",
        QQOfficialTargetKind.Group => "group",
        QQOfficialTargetKind.Channel => "channel",
        QQOfficialTargetKind.DirectMessage => "dms",
        _ => throw new ArgumentOutOfRangeException(nameof(Kind))
    }, Id);

    public static string User(string appId, string id) => Scope(appId, "user", id);
    public static string GuildUser(string appId, string id) => Scope(appId, "guild-user", id);

    public static bool TryParse(string value, string appId, out QQOfficialAddress address)
    {
        address = null!;
        var parts = value.Split(':');
        if (parts.Length != 4 || parts[0] != "qqbot" || parts[1] != appId || !ValidId(parts[3])) return false;
        var kind = parts[2] switch
        {
            "user" => QQOfficialTargetKind.User,
            "group" => QQOfficialTargetKind.Group,
            "channel" => QQOfficialTargetKind.Channel,
            "dms" => QQOfficialTargetKind.DirectMessage,
            _ => (QQOfficialTargetKind?)null
        };
        if (kind is null) return false;
        address = new QQOfficialAddress(kind.Value, parts[3]);
        return true;
    }

    private static string Scope(string appId, string kind, string id)
    {
        if (string.IsNullOrEmpty(appId) || !appId.All(char.IsAsciiDigit) || !ValidId(id))
            throw new ArgumentException("QQ Bot identifier is invalid.");
        return $"qqbot:{appId}:{kind}:{id}";
    }

    private static bool ValidId(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 256
        && !id.Any(c => c == ':' || char.IsControl(c) || char.IsWhiteSpace(c));
}
