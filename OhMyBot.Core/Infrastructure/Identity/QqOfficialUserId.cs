namespace OhMyBot.Core.Infrastructure.Identity;

// 只接受网关已按 AppID 分区的用户标识。群、频道、私信的会话 ID 不能用来建用户档案。
internal static class QqOfficialUserId
{
    public static bool IsValid(string uid) => AppId(uid) is not null;

    public static bool IsSameApp(string caller, string target)
        => AppId(caller) is { } appId && appId == AppId(target);

    private static string? AppId(string uid)
    {
        if (string.IsNullOrEmpty(uid) || uid.Length > 128
            || uid.Split(':') is not ["qqbot", { Length: > 0 } appId, "user" or "guild-user", { Length: > 0 } id])
            return null;

        return appId.All(char.IsAsciiDigit) && !id.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
            ? appId : null;
    }
}
