namespace OhMyBot.Core.Commanding.Commands;

[Flags]
public enum SupportedPlatforms
{
    None = 0,
    Telegram = 1,
    QQ = 2,
    QQOfficial = 4,
    All = Telegram | QQ | QQOfficial
}
