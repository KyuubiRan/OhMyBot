namespace OhMyBot.QQBot;

public sealed class QQBotClientOptions
{
    public string AppId { get; set; } = string.Empty;
    public string AppSecret { get; set; } = string.Empty;
    public Uri ApiBaseUri { get; set; } = new("https://api.bot.qq.com/");
    public Uri TokenEndpointUri { get; set; } = new("https://api.bot.qq.com/app/getAppAccessToken");
    public TimeSpan TokenRefreshSkew { get; set; } = TimeSpan.FromSeconds(30);
    public int MaximumResponseBytes { get; set; } = 4 * 1024 * 1024;

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(AppId);
        ArgumentException.ThrowIfNullOrWhiteSpace(AppSecret);
        ValidateEndpoint(ApiBaseUri, nameof(ApiBaseUri));
        ValidateEndpoint(TokenEndpointUri, nameof(TokenEndpointUri));
        if (!ApiBaseUri.AbsolutePath.EndsWith('/') || ApiBaseUri.Query.Length != 0 || ApiBaseUri.Fragment.Length != 0)
            throw new ArgumentException("The API base URI must end in '/' without a query or fragment.", nameof(ApiBaseUri));
        if (TokenRefreshSkew < TimeSpan.Zero || TokenRefreshSkew > TimeSpan.FromSeconds(60))
            throw new ArgumentOutOfRangeException(nameof(TokenRefreshSkew), "Token refresh must remain within QQ's 60-second overlap.");
        if (MaximumResponseBytes is < 1024 or > 64 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(MaximumResponseBytes));
    }

    private static void ValidateEndpoint(Uri uri, string name)
    {
        ArgumentNullException.ThrowIfNull(uri, name);
        if (!uri.IsAbsoluteUri || uri.UserInfo.Length != 0 || (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)))
            throw new ArgumentException("QQ endpoints must use HTTPS (HTTP is allowed only for loopback tests).", name);
    }
}
