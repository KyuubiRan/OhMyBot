using OhMyBot.QQOfficialGateway;

namespace OhMyBot.Tests;

[TestClass]
public sealed class QQOfficialCredentialTests
{
    [TestMethod]
    public void CredentialFilesTrimWhitespaceAndExplicitValuesTakePrecedence()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, " 12345\n");
            var options = new QQOfficialGatewayOptions { AppIdFile = path, AppSecretFile = path };
            options.LoadCredentialFiles();
            Assert.AreEqual("12345", options.AppId);
            Assert.AreEqual("12345", options.AppSecret);
            options.AppId = "67890";
            options.AppSecret = "explicit";
            options.AppIdFile = options.AppSecretFile = Path.Combine(path, "missing");
            options.LoadCredentialFiles();
            Assert.AreEqual("67890", options.AppId);
            Assert.AreEqual("explicit", options.AppSecret);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public void MissingCredentialFileReportsSettingWithoutLeakingFileContentOrPath()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var options = new QQOfficialGatewayOptions { AppSecretFile = path };
        var error = Assert.Throws<InvalidOperationException>(options.LoadCredentialFiles);
        StringAssert.Contains(error.Message, "AppSecretFile");
        Assert.IsFalse(error.ToString().Contains(path, StringComparison.Ordinal));
    }
}
