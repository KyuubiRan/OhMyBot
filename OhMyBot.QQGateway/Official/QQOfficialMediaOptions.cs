using OhMyBot.Contracts;

namespace OhMyBot.QQOfficialGateway;

public sealed class QQOfficialMediaOptions
{
    public int MaximumContentBytes { get; set; } = CommandMediaLimits.MaxContentBytes;
    public TimeSpan TransferTimeout { get; set; } = TimeSpan.FromSeconds(60);
    public string[] AllowedDownloadHosts { get; set; } = ["qpic.cn", "gtimg.cn", "multimedia.nt.qq.com.cn", "multimedia.nt.qq.com"];
    public string[] AllowedUploadHosts { get; set; } = ["myqcloud.com", "cos.qq.com"];
}

public sealed class QQOfficialMediaException(string errorCode, string userMessage) : IOException(userMessage)
{
    public string ErrorCode { get; } = errorCode;
    public string UserMessage { get; } = userMessage;
}
