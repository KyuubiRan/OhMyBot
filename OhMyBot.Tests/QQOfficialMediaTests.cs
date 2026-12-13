using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using OhMyBot.Contracts.Grpc;
using OhMyBot.QQBot;
using OhMyBot.QQOfficialGateway;

namespace OhMyBot.Tests;

[TestClass]
public sealed class QQOfficialMediaTests
{
    [TestMethod]
    [DataRow("Group", 1, "image/png", "converted.png")]
    [DataRow("User", 4, "video/webm", "converted.webm")]
    [DataRow("User", 1, "image/gif", "converted.gif")]
    [DataRow("Group", 1, "image/webp", "converted.webp")]
    [DataRow("User", 1, "image/bmp", "converted.bmp")]
    [DataRow("User", 4, "image/x-icon", "converted.ico")]
    [DataRow("Group", 4, "image/tiff", "converted.tiff")]
    [DataRow("User", 4, "image/avif", "converted.avif")]
    public async Task LocalAttachmentUploadsWithoutActiveSendAndPreservesReplyContext(string kind, int fileType, string contentType, string fileName)
    {
        var bytes = "fixture bytes"u8.ToArray();
        var paths = new List<string>();
        using var apiHttp = new HttpClient(new Handler(async (request, token) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("getAppAccessToken")) return Token();
            Assert.AreEqual("QQBot fixture-token", request.Headers.Authorization?.ToString());
            paths.Add(path);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = json.RootElement;
            if (path.EndsWith("/files"))
            {
                Assert.AreEqual(fileType, body.GetProperty("file_type").GetInt32());
                Assert.AreEqual(fileName, body.GetProperty("file_name").GetString());
                Assert.IsFalse(body.GetProperty("srv_send_msg").GetBoolean());
                CollectionAssert.AreEqual(bytes, Convert.FromBase64String(body.GetProperty("file_data").GetString()!));
                return Json("{\"file_info\":\"fixture-file-info\",\"ttl\":300}");
            }
            Assert.AreEqual(7, body.GetProperty("msg_type").GetInt32());
            Assert.AreEqual("source-message", body.GetProperty("msg_id").GetString());
            Assert.AreEqual(3, body.GetProperty("msg_seq").GetInt32());
            Assert.AreEqual("fixture-file-info", body.GetProperty("media").GetProperty("file_info").GetString());
            return Json("{\"id\":\"sent-file\"}");
        }));
        using var client = Client(apiHttp);
        using var mediaHttp = NoNetwork();
        var transfer = new QQOfficialMediaTransfer(client, mediaHttp);
        var request = new QQBotMessageRequest { MessageId = "source-message", MessageSequence = 3, Content = "result" };
        var result = await transfer.SendAsync(kind, "target", request, Attachment(bytes, contentType, fileName));
        Assert.AreEqual("sent-file", result.Id);
        Assert.AreEqual(0, request.MessageType);
        Assert.IsNull(request.Media);
        var prefix = kind == "Group" ? "/v2/groups/target" : "/v2/users/target";
        CollectionAssert.AreEqual(new[] { prefix + "/files", prefix + "/messages" }, paths);
    }

    [TestMethod]
    [DataRow("Channel", "/channels/channel-target/messages")]
    public async Task ChannelImageUsesMultipartWithNestedJsonAndNoGroupFields(string kind, string path)
    {
        var image = new byte[] { 1, 2, 3, 4 };
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("getAppAccessToken")) return Token();
            Assert.AreEqual(path, request.RequestUri.AbsolutePath);
            Assert.AreEqual("QQBot fixture-token", request.Headers.Authorization?.ToString());
            Assert.IsInstanceOfType<MultipartFormDataContent>(request.Content);
            var form = (MultipartFormDataContent)request.Content;
            var fields = form.ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
            Assert.AreEqual("source", await fields["msg_id"].ReadAsStringAsync(token));
            Assert.AreEqual("caption", await fields["content"].ReadAsStringAsync(token));
            Assert.AreEqual("image/png", fields["file_image"].Headers.ContentType?.MediaType);
            CollectionAssert.AreEqual(image, await fields["file_image"].ReadAsByteArrayAsync(token));
            using var reference = JsonDocument.Parse(await fields["message_reference"].ReadAsStringAsync(token));
            Assert.AreEqual("quoted", reference.RootElement.GetProperty("message_id").GetString());
            Assert.IsFalse(fields.ContainsKey("msg_type"));
            Assert.IsFalse(fields.ContainsKey("msg_seq"));
            Assert.IsFalse(fields.ContainsKey("media"));
            return Json("{\"id\":\"multipart-result\"}");
        }));
        using var client = Client(http);
        using var media = NoNetwork();
        var transfer = new QQOfficialMediaTransfer(client, media);
        var sent = await transfer.SendAsync(kind, "channel-target", new QQBotMessageRequest
        {
            Content = "caption", MessageId = "source", MessageSequence = 4,
            MessageReference = new QQBotMessageReference { MessageId = "quoted" }
        }, Attachment(image));
        Assert.AreEqual("multipart-result", sent.Id);
    }

    [TestMethod]
    [DataRow("Channel", "video/webm", "result.webm", "ChannelFileUnsupported")]
    [DataRow("Channel", "image/avif", "result.avif", "ChannelFileUnsupported")]
    [DataRow("Channel", "image/tiff", "result.tiff", "ChannelFileUnsupported")]
    [DataRow("DirectMessage", "image/png", "result.png", "DirectMessageMediaUnsupported")]
    [DataRow("dms", "video/webm", "result.webm", "DirectMessageMediaUnsupported")]
    public async Task UnsupportedChannelAndDirectMediaAreExplainedBeforeCallingApi(string kind, string contentType, string fileName, string errorCode)
    {
        using var api = NoNetwork();
        using var client = Client(api);
        using var media = NoNetwork();
        var error = await Assert.ThrowsAsync<QQOfficialMediaException>(() => new QQOfficialMediaTransfer(client, media)
            .SendAsync(kind, "channel", new(), Attachment([1], contentType, fileName)));
        Assert.AreEqual(errorCode, error.ErrorCode);
        StringAssert.Contains(error.UserMessage, "QQ 单聊或群聊");
    }

    [TestMethod]
    [DataRow(3_145_739)]
    [DataRow(10_002_433)]
    public async Task LargeLocalFileUsesOrderedPresignedPartsWithoutApiCredentialsAndChecksums(int size)
    {
        var bytes = new byte[size];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i % 251);
        var firstSize = (bytes.Length + 1) / 2;
        var steps = new List<string>();
        using var api = new HttpClient(new Handler(async (request, token) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("getAppAccessToken")) return Token();
            Assert.AreEqual("QQBot fixture-token", request.Headers.Authorization?.ToString());
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = json.RootElement;
            if (path.EndsWith("/upload_prepare"))
            {
                steps.Add("prepare");
                Assert.AreEqual(bytes.Length.ToString(), body.GetProperty("file_size").GetString());
                Assert.AreEqual(Hex(MD5.HashData(bytes)), body.GetProperty("md5").GetString());
                Assert.AreEqual(Hex(SHA1.HashData(bytes)), body.GetProperty("sha1").GetString());
                Assert.AreEqual(Hex(MD5.HashData(bytes.AsSpan(0, Math.Min(bytes.Length, 10_002_432)))), body.GetProperty("md5_10m").GetString());
                return Json(JsonSerializer.Serialize(new
                {
                    upload_id = "fixture-upload", block_size = firstSize.ToString(),
                    parts = new[]
                    {
                        new { index = 0, block_size = firstSize.ToString(), presigned_url = "https://bucket.cos.myqcloud.com/part0?sign=fixture" },
                        new { index = 1, block_size = (bytes.Length - firstSize).ToString(), presigned_url = "https://bucket.cos.myqcloud.com/part1?sign=fixture" }
                    }
                }));
            }
            if (path.EndsWith("/upload_part_finish"))
            {
                var index = body.GetProperty("part_index").GetInt32();
                steps.Add("finish" + index);
                var block = index == 0 ? bytes.AsSpan(0, firstSize) : bytes.AsSpan(firstSize);
                Assert.AreEqual(Hex(MD5.HashData(block)), body.GetProperty("md5").GetString());
                Assert.AreEqual(block.Length.ToString(), body.GetProperty("block_size").GetString());
                return Json("{}");
            }
            if (path.EndsWith("/files"))
            {
                steps.Add("merge");
                Assert.AreEqual("fixture-upload", body.GetProperty("upload_id").GetString());
                Assert.IsFalse(body.TryGetProperty("file_data", out _));
                Assert.IsFalse(body.GetProperty("srv_send_msg").GetBoolean());
                return Json("{\"file_info\":\"large-file\"}");
            }
            steps.Add("message");
            Assert.AreEqual("large-file", body.GetProperty("media").GetProperty("file_info").GetString());
            return Json("{\"id\":\"large-result\"}");
        }));
        using var client = Client(api);
        using var media = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.AreEqual(HttpMethod.Put, request.Method);
            Assert.IsNull(request.Headers.Authorization);
            Assert.IsFalse(request.Headers.Contains("Cookie"));
            var index = request.RequestUri!.AbsolutePath.EndsWith('0') ? 0 : 1;
            steps.Add("put" + index);
            var block = await request.Content!.ReadAsByteArrayAsync(token);
            CollectionAssert.AreEqual(index == 0 ? bytes[..firstSize] : bytes[firstSize..], block);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var transfer = Transfer(client, media);
        await transfer.SendAsync("Group", "target", new QQBotMessageRequest { MessageId = "source", MessageSequence = 1 },
            Attachment(bytes, "application/octet-stream", "large.bin"));
        CollectionAssert.AreEqual(new[] { "prepare", "put0", "finish0", "put1", "finish1", "merge", "message" }, steps);
    }

    [TestMethod]
    public async Task ProtocolRelativeMediaDownloadsWithSizeTypeAndSafeName()
    {
        using var api = NoNetwork();
        using var client = Client(api);
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Assert.AreEqual("https://gchat.qpic.cn/fixture", request.RequestUri!.AbsoluteUri);
            Assert.IsNull(request.Headers.Authorization);
            var content = new ByteArrayContent([1, 2, 3]);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }));
        var transfer = Transfer(client, http);
        var media = await transfer.DownloadAsync([new QQBotAttachment
        {
            Url = "//gchat.qpic.cn/fixture", Filename = "../../safe.png", ContentType = "image/png", Size = 3, Width = 20, Height = 30
        }]);
        Assert.IsNotNull(media);
        Assert.AreEqual("safe.png", media.FileName);
        Assert.AreEqual(CommandMediaKind.Photo, media.Kind);
        Assert.AreEqual(20, media.Width);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, media.Content.ToByteArray());
    }

    [TestMethod]
    [DataRow("image/bmp", "picture.bmp")]
    [DataRow("image/x-ms-bmp", "picture.bmp")]
    [DataRow("image/x-icon", "picture.ico")]
    [DataRow("image/vnd.microsoft.icon", "picture.ico")]
    [DataRow("image/tiff", "picture.tif")]
    [DataRow("image/x-tiff", "picture.tiff")]
    [DataRow("image/avif", "picture.avif")]
    [DataRow("image/heic", "picture.heic")]
    [DataRow("image/heif", "picture.heif")]
    [DataRow("image/apng", "picture.apng")]
    public async Task AdditionalImageInputMimesAreDownloaded(string contentType, string fileName)
    {
        using var api = NoNetwork();
        using var client = Client(api);
        var downloads = 0;
        using var http = new HttpClient(new Handler((request, _) =>
        {
            downloads++;
            Assert.IsNull(request.Headers.Authorization);
            var content = new ByteArrayContent([1, 2, 3]);
            content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }));
        var media = await Transfer(client, http).DownloadAsync([new QQBotAttachment
        {
            Url = "https://gchat.qpic.cn/fixture", Filename = fileName, ContentType = contentType
        }]);
        Assert.IsNotNull(media);
        Assert.AreEqual(1, downloads);
        Assert.AreEqual(contentType, media.ContentType);
        Assert.AreEqual(fileName, media.FileName);
        Assert.AreEqual(CommandMediaKind.Photo, media.Kind);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, media.Content.ToByteArray());
    }

    [TestMethod]
    [DataRow("picture.bmp", "image/bmp")]
    [DataRow("picture.ico", "image/vnd.microsoft.icon")]
    [DataRow("picture.tif", "image/tiff")]
    [DataRow("picture.TIFF", "image/tiff")]
    [DataRow("picture.avif", "image/avif")]
    [DataRow("picture.heic", "image/heic")]
    [DataRow("picture.heif", "image/heif")]
    [DataRow("picture.apng", "image/apng")]
    public async Task AdditionalImageExtensionsAreDownloadedWithGenericContentType(string fileName, string expectedType)
    {
        using var api = NoNetwork();
        using var client = Client(api);
        using var http = new HttpClient(new Handler((_, _) =>
        {
            var content = new ByteArrayContent([1, 2, 3]);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }));
        var media = await Transfer(client, http).DownloadAsync([new QQBotAttachment
        {
            Url = "https://gchat.qpic.cn/fixture", Filename = fileName, ContentType = "application/octet-stream"
        }]);
        Assert.IsNotNull(media);
        Assert.AreEqual(expectedType, media.ContentType);
        Assert.AreEqual(fileName, media.FileName);
        Assert.AreEqual(CommandMediaKind.Photo, media.Kind);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, media.Content.ToByteArray());
    }

    [TestMethod]
    [DataRow("application/pdf", "file.pdf")]
    [DataRow("application/zip", "archive.zip")]
    [DataRow("text/html", "picture.png")]
    [DataRow("image/svg+xml", "picture.png")]
    [DataRow("application/octet-stream", "archive.zip")]
    [DataRow("image/x-unknown", "picture.unknown")]
    public async Task UnlistedInputTypesRemainRejectedWithoutDownloading(string contentType, string fileName)
    {
        using var api = NoNetwork();
        using var client = Client(api);
        using var mediaHttp = NoNetwork();
        var media = await Transfer(client, mediaHttp).DownloadAsync([new QQBotAttachment
        {
            Url = "https://gchat.qpic.cn/fixture", Filename = fileName, ContentType = contentType
        }]);
        Assert.IsNull(media);
    }

    [TestMethod]
    [DataRow("http://gchat.qpic.cn/file.png")]
    [DataRow("https://gchat.qpic.cn.evil.example/file.png")]
    [DataRow("https://user:password@gchat.qpic.cn/file.png")]
    [DataRow("https://gchat.qpic.cn:444/file.png")]
    [DataRow("https://127.0.0.1/file.png")]
    public async Task UntrustedMediaUrlsNeverReachHttp(string url)
    {
        using var api = NoNetwork();
        using var client = Client(api);
        using var http = NoNetwork();
        var error = await Assert.ThrowsAsync<QQOfficialMediaException>(() => Transfer(client, http).DownloadAsync([IncomingAttachment(url)]));
        Assert.AreEqual("MediaUrlRejected", error.ErrorCode);
        Assert.IsFalse(error.Message.Contains(url));
    }

    [TestMethod]
    [DataRow("127.0.0.1")]
    [DataRow("10.0.0.8")]
    [DataRow("169.254.169.254")]
    [DataRow("::1")]
    [DataRow("::ffff:127.0.0.1")]
    [DataRow("fc00::1")]
    public async Task TrustedHostWithPrivateDnsAddressNeverReachesHttp(string address)
    {
        using var api = NoNetwork();
        using var client = Client(api);
        using var http = NoNetwork();
        var transfer = new QQOfficialMediaTransfer(client, http, resolveHost: (_, _) => Task.FromResult(new[] { IPAddress.Parse(address) }));
        var error = await Assert.ThrowsAsync<QQOfficialMediaException>(() => transfer.DownloadAsync([IncomingAttachment()]));
        Assert.AreEqual("MediaUrlRejected", error.ErrorCode);
    }

    [TestMethod]
    public async Task RedirectAndHtmlResponseAreRejected()
    {
        using var api = NoNetwork();
        using var client = Client(api);
        using var redirect = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
        {
            Headers = { Location = new Uri("https://example.com/unsafe") }
        })));
        var error = await Assert.ThrowsAsync<QQOfficialMediaException>(() => Transfer(client, redirect).DownloadAsync([IncomingAttachment()]));
        Assert.AreEqual("MediaRedirectRejected", error.ErrorCode);
        using var html = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>fixture</html>", Encoding.UTF8, "text/html")
        })));
        error = await Assert.ThrowsAsync<QQOfficialMediaException>(() => Transfer(client, html).DownloadAsync([IncomingAttachment()]));
        Assert.AreEqual("MediaTypeUnsupported", error.ErrorCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MediaDownloadSizeLimitCoversDeclaredSizeAndUnknownLengthBody(bool unknownLength)
    {
        using var api = NoNetwork();
        using var client = Client(api);
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnknownLengthContent([1, 2, 3, 4, 5])
        })));
        var transfer = Transfer(client, http, new QQOfficialMediaOptions { MaximumContentBytes = 4 });
        var attachment = IncomingAttachment();
        attachment.Size = unknownLength ? null : 5;
        var error = await Assert.ThrowsAsync<QQOfficialMediaException>(() => transfer.DownloadAsync([attachment]));
        Assert.AreEqual("MediaSizeInvalid", error.ErrorCode);
    }

    [TestMethod]
    public void MediaClientWithDefaultCredentialsHeaderIsRejected()
    {
        using var api = NoNetwork();
        using var client = Client(api);
        using var http = NoNetwork();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-must-not-leak");
        Assert.Throws<ArgumentException>(() => new QQOfficialMediaTransfer(client, http));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(5)]
    public void LocalPreflightRejectsEmptyOrOversizedBytesWithoutNetwork(int size)
    {
        using var api = NoNetwork();
        using var client = Client(api);
        using var media = NoNetwork();
        var transfer = new QQOfficialMediaTransfer(client, media, new QQOfficialMediaOptions { MaximumContentBytes = 4 });
        var error = Assert.Throws<QQOfficialMediaException>(() => transfer.ValidateAttachment("Group", Attachment(new byte[size])));
        Assert.AreEqual("MediaSizeInvalid", error.ErrorCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MediaRouteForwardsOwnOrCachedReferencedAttachment(bool ownAttachment)
    {
        var core = new CapturingRouter();
        var options = new QQOfficialGatewayOptions { AppId = "123" };
        using var api = NoNetwork();
        using var client = Client(api);
        var requested = new List<string>();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            requested.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        }));
        var references = new QQOfficialReferenceCache(TimeProvider.System);
        var target = new QQOfficialAddress(QQOfficialTargetKind.Group, "group");
        var origin = new QQOfficialInboundMessage(new QQBotIncomingMessage
        {
            Id = "origin", Attachments = [IncomingAttachment("https://gchat.qpic.cn/referenced.png")]
        }, target, "chat", "user", BotChatType.Group, string.Empty);
        references.RememberIncoming(origin);
        var incoming = new QQOfficialInboundMessage(new QQBotIncomingMessage
        {
            Id = "command", MessageReference = new QQBotMessageReference { MessageId = "origin" },
            Attachments = ownAttachment ? [IncomingAttachment("https://gchat.qpic.cn/own.png")] : null
        }, target, "chat", "user", BotChatType.Group, "/imgcvt png");
        var gateway = new QQOfficialCommandGateway(core, options, references, Transfer(client, http));
        await gateway.ReloadAsync();
        await gateway.ExecuteAsync(incoming);
        Assert.IsNotNull(core.Request?.ReplyMedia);
        Assert.AreEqual("image/png", core.Request.ReplyMedia.ContentType);
        Assert.AreEqual("imgcvt", core.Request.Command);
        CollectionAssert.AreEqual(new[] { ownAttachment ? "/own.png" : "/referenced.png" }, requested);
    }

    private static QQBotClient Client(HttpClient http) => new(http, new QQBotClientOptions { AppId = "123", AppSecret = "fixture-secret" });
    private static QQOfficialMediaTransfer Transfer(QQBotClient client, HttpClient http, QQOfficialMediaOptions? options = null)
        => new(client, http, options, (_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }));
    private static HttpClient NoNetwork() => new(new Handler((_, _) => throw new AssertFailedException("Unexpected network request.")));
    private static QQBotAttachment IncomingAttachment(string url = "https://gchat.qpic.cn/fixture.png")
        => new() { Url = url, Filename = "fixture.png", ContentType = "image/png" };
    private static QqAttachment Attachment(byte[] bytes, string contentType = "image/png", string fileName = "converted.png")
        => new() { Content = ByteString.CopyFrom(bytes), ContentType = contentType, FileName = fileName };
    private static HttpResponseMessage Token() => Json("{\"access_token\":\"fixture-token\",\"expires_in\":7200}");
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handler(request, cancellationToken);
    }

    private sealed class UnknownLengthContent(byte[] data) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(data).AsTask();
    }

    private sealed class CapturingRouter : IQQOfficialCommandRouterClient
    {
        public CommandRequest? Request { get; private set; }
        public Task<GetRoutesResponse> GetRoutesAsync(GetRoutesRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new GetRoutesResponse { Routes = { new RouteDescriptor { Command = "imgcvt", SupportPlatforms = 4, AcceptsReplyMedia = true } } });
        public Task<CommandResponse> ExecuteCommandAsync(CommandRequest request, CancellationToken cancellationToken = default)
        { Request = request; return Task.FromResult(new CommandResponse()); }
        public Task<CommandResponse> ExecuteCallbackAsync(CallbackRequest request, CancellationToken cancellationToken = default) => Task.FromResult(new CommandResponse());
        public Task<CommandResponse> ExecuteMenuSelectionAsync(QqMenuSelectionRequest request, CancellationToken cancellationToken = default) => Task.FromResult(new CommandResponse());
        public Task<BindQqMenuResponse> BindMenuAsync(BindQqMenuRequest request, CancellationToken cancellationToken = default) => Task.FromResult(new BindQqMenuResponse());
        public Task<UserProfileResponse> RecordUserProfileAsync(UserProfileRequest request, CancellationToken cancellationToken = default) => Task.FromResult(new UserProfileResponse());
    }
}
