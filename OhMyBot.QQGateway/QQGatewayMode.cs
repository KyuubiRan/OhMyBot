namespace OhMyBot.QQGateway;

public enum QQGatewayMode { OneBot, Official, Both }

public static class QQGatewayModes
{
    public static QQGatewayMode Parse(string? value)
        => string.IsNullOrWhiteSpace(value) ? QQGatewayMode.OneBot
            : value.Trim().ToLowerInvariant() switch
            {
                "onebot" => QQGatewayMode.OneBot,
                "official" => QQGatewayMode.Official,
                "both" => QQGatewayMode.Both,
                _ => throw new InvalidOperationException("QQ:Mode 必须是 OneBot、Official 或 Both。")
            };

    public static bool UsesOneBot(this QQGatewayMode mode) => mode is QQGatewayMode.OneBot or QQGatewayMode.Both;
    public static bool UsesOfficial(this QQGatewayMode mode) => mode is QQGatewayMode.Official or QQGatewayMode.Both;
}
