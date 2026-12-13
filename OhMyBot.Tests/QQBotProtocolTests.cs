using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using OhMyBot.QQBot;

namespace OhMyBot.Tests;

[TestClass]
public sealed class QQBotProtocolTests
{
    // Published protocol test vectors, not credentials for a real bot.
    private const string VectorSecret = "naOC0ocQE3shWLAfffVLB1rhYPG7";
    private const string VectorTimestamp = "1725442341";
    private const string VectorBody = "{ \"op\": 0,\"d\": {}, \"t\": \"GATEWAY_EVENT_NAME\"}";
    // Independently checked with Go's crypto/ed25519. sign.html's printed dispatch signature does not match its printed body.
    private const string VectorSignature = "2eb9983ebb8bb209e78fd095942f58e442656656e7975d01e64f9023a84b7c964290fdd40e5500c33867ccfe9563b7e0b6bac0e1d42c13e787b304fd51f71102";

    [TestMethod]
    public async Task ConcurrentMessagesShareOneCamelCaseTokenRequestAndUseAuthorizationHeader()
    {
        var tokenCalls = 0;
        using var handler = new FakeHandler(async (request, token) =>
        {
            if (request.Path == "/app/getAppAccessToken")
            {
                Interlocked.Increment(ref tokenCalls);
                await Task.Delay(10, token);
                using var json = JsonDocument.Parse(request.Body!);
                Assert.AreEqual("app-test", json.RootElement.GetProperty("appId").GetString());
                Assert.AreEqual("secret-test", json.RootElement.GetProperty("clientSecret").GetString());
                Assert.IsFalse(json.RootElement.TryGetProperty("app_id", out _));
                Assert.IsNull(request.Authorization);
                return Json("{\"access_token\":\"token-test\",\"expires_in\":\"7200\"}");
            }
            Assert.AreEqual("QQBot token-test", request.Authorization);
            return Json("{\"id\":\"sent-id\",\"timestamp\":\"2026-10-27T12:00:00+08:00\"}");
        });
        using var http = new HttpClient(handler);
        using var client = Client(http);
        var replies = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => client.SendC2CMessageAsync("user", new QQBotMessageRequest
        {
            Content = "hello", MessageId = "incoming", MessageSequence = i + 1
        })));
        Assert.AreEqual(1, tokenCalls);
        Assert.AreEqual(24, replies.Length);
        Assert.IsTrue(replies.All(reply => reply.Id == "sent-id"));
    }

    [TestMethod]
    public async Task TokenRefreshUsesRequestStartAndAcceptsNumericExpiresIn()
    {
        var clock = new Clock(DateTimeOffset.Parse("2026-10-27T00:00:00Z"));
        var requests = 0;
        using var handler = new FakeHandler((request, _) =>
        {
            if (request.Path == "/app/getAppAccessToken")
            {
                var current = Interlocked.Increment(ref requests);
                clock.Advance(TimeSpan.FromSeconds(15));
                return Task.FromResult(Json($"{{\"access_token\":\"token-{current}\",\"expires_in\":7200}}"));
            }
            return Task.FromResult(Json("{\"id\":\"bot\"}"));
        });
        using var http = new HttpClient(handler);
        using var client = Client(http, clock);
        Assert.AreEqual("token-1", await client.GetAccessTokenAsync());
        clock.Advance(TimeSpan.FromSeconds(7154));
        Assert.AreEqual("token-1", await client.GetAccessTokenAsync());
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual("token-2", await client.GetAccessTokenAsync());
        Assert.AreEqual(2, requests);
    }

    [TestMethod]
    public async Task TokenBusinessFailureWithHttp200NeverLeaksServerBodyOrCredentials()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Json("{\"code\":100016,\"message\":\"secret-test leaked-upstream\"}")));
        using var http = new HttpClient(handler);
        using var client = Client(http);
        var error = await Assert.ThrowsAsync<QQBotApiException>(() => client.GetMeAsync());
        Assert.AreEqual(100016L, error.ErrorCode);
        Assert.AreEqual(HttpStatusCode.OK, error.StatusCode);
        Assert.DoesNotContain("secret-test", error.ToString());
        Assert.DoesNotContain("leaked-upstream", error.ToString());
        Assert.AreEqual(1, handler.Requests.Count);
    }

    [TestMethod]
    public async Task MessageBusinessErrorKeepsTraceIdWithoutRetryOrResponseBody()
    {
        using var handler = new FakeHandler((request, _) => Task.FromResult(request.Path == "/app/getAppAccessToken"
            ? Token() : Json("{\"err_code\":40054005,\"message\":\"private-user-data\",\"trace_id\":\"trace-test-1\"}")));
        using var http = new HttpClient(handler);
        using var client = Client(http);
        var error = await Assert.ThrowsAsync<QQBotApiException>(() => client.SendGroupMessageAsync("group", new QQBotMessageRequest { Content = "hello" }));
        Assert.AreEqual(40054005L, error.ErrorCode);
        Assert.AreEqual("trace-test-1", error.TraceId);
        Assert.DoesNotContain("private-user-data", error.ToString());
        Assert.AreEqual(1, handler.Requests.Count(request => request.Path == "/v2/groups/group/messages"));
    }

    [TestMethod]
    public async Task RejectedTokenIsInvalidatedForNextCallWithoutRetryingCurrentPost()
    {
        var tokenRequests = 0;
        var sendRequests = 0;
        using var handler = new FakeHandler((request, _) =>
        {
            if (request.Path == "/app/getAppAccessToken")
                return Task.FromResult(Token("token-" + Interlocked.Increment(ref tokenRequests)));
            var count = Interlocked.Increment(ref sendRequests);
            return Task.FromResult(count == 1 ? Json("{\"err_code\":11243}", HttpStatusCode.Unauthorized) : Json("{\"id\":\"sent\"}"));
        });
        using var http = new HttpClient(handler);
        using var client = Client(http);
        await Assert.ThrowsAsync<QQBotApiException>(() => client.SendC2CMessageAsync("user", new QQBotMessageRequest { Content = "one" }));
        Assert.AreEqual(1, sendRequests);
        await client.SendC2CMessageAsync("user", new QQBotMessageRequest { Content = "two" });
        Assert.AreEqual(2, sendRequests);
        Assert.AreEqual(2, tokenRequests);
        Assert.AreEqual("QQBot token-2", handler.Requests.Last().Authorization);
    }

    [TestMethod]
    public async Task ApiPathsRejectOtherOriginsFragmentsAndTraversalBeforeFetchingSecrets()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Token()));
        using var http = new HttpClient(handler);
        using var client = Client(http);
        foreach (var path in new[] { "https://other.example/test", "//other.example/test", "\\\\other.example/test", "../test", "v2/%2e%2e/test", "users/@me#fragment" })
            await Assert.ThrowsAsync<ArgumentException>(() => client.SendAsync<JsonElement>(HttpMethod.Get, path));
        Assert.AreEqual(0, handler.Requests.Count);
    }

    [TestMethod]
    public async Task RootedRelativeApiPathsStayOnConfiguredOrigin()
    {
        using var handler = new FakeHandler((request, _) => Task.FromResult(request.Path == "/app/getAppAccessToken" ? Token() : Json("{\"id\":\"bot\"}")));
        using var http = new HttpClient(handler);
        using var client = Client(http);
        var result = await client.SendAsync<QQBotUser>(HttpMethod.Get, "/users/@me");
        Assert.AreEqual("bot", result.Id);
        Assert.AreEqual("/users/@me", handler.Requests.Last().Path);
    }

    [TestMethod]
    [DataRow("c2c", "/v2/users/open%2Fid/messages")]
    [DataRow("group", "/v2/groups/open%2Fid/messages")]
    [DataRow("channel", "/channels/open%2Fid/messages")]
    [DataRow("direct", "/dms/open%2Fid/messages")]
    public async Task MessageCallsUseCorrectScenePathAndPreserveReplySequenceAndExtensions(string scene, string expectedPath)
    {
        using var handler = new FakeHandler((request, _) => Task.FromResult(request.Path == "/app/getAppAccessToken"
            ? Token() : Json("{\"id\":\"outgoing\",\"ext_info\":{\"ref_idx\":\"REFIDX_1==\"}}")));
        using var http = new HttpClient(handler);
        using var client = Client(http);
        var message = new QQBotMessageRequest
        {
            Content = "hello", MessageId = "incoming", MessageSequence = 3,
            AdditionalData = new() { ["future_field"] = JsonSerializer.SerializeToElement(new { Enabled = true }) }
        };
        var result = scene switch
        {
            "c2c" => await client.SendC2CMessageAsync("open/id", message),
            "group" => await client.SendGroupMessageAsync("open/id", message),
            "channel" => await client.SendChannelMessageAsync("open/id", message),
            _ => await client.SendDirectMessageAsync("open/id", message)
        };
        Assert.AreEqual("outgoing", result.Id);
        Assert.AreEqual("REFIDX_1==", result.ExtInfo?.RefIdx);
        var sent = handler.Requests.Last();
        Assert.AreEqual(expectedPath, sent.Path);
        using var json = JsonDocument.Parse(sent.Body!);
        Assert.AreEqual("incoming", json.RootElement.GetProperty("msg_id").GetString());
        if (scene is "c2c" or "group") Assert.AreEqual(3, json.RootElement.GetProperty("msg_seq").GetInt32());
        else
        {
            Assert.IsFalse(json.RootElement.TryGetProperty("msg_seq", out _));
            Assert.IsFalse(json.RootElement.TryGetProperty("msg_type", out _));
        }
        Assert.IsTrue(json.RootElement.GetProperty("future_field").GetProperty("Enabled").GetBoolean());
        Assert.IsFalse(json.RootElement.TryGetProperty("event_id", out _));
    }

    [TestMethod]
    public async Task EmptyDeleteAndInteractionResponsesAreSuccessful()
    {
        using var handler = new FakeHandler((request, _) => Task.FromResult(request.Path == "/app/getAppAccessToken"
            ? Token() : new HttpResponseMessage(HttpStatusCode.NoContent)));
        using var http = new HttpClient(handler);
        using var client = Client(http);
        await client.DeleteC2CMessageAsync("user", "message");
        await client.DeleteGroupMessageAsync("group", "message");
        await client.AcknowledgeInteractionAsync("interaction");
        CollectionAssert.AreEqual(new[] { "POST", "DELETE", "DELETE", "PUT" }, handler.Requests.Select(r => r.Method).ToArray());
    }

    [TestMethod]
    public async Task MediaMergeAndPrepareKeepStringSizeAndFutureFields()
    {
        using var handler = new FakeHandler((request, _) => Task.FromResult(request.Path == "/app/getAppAccessToken" ? Token()
            : request.Path.EndsWith("upload_prepare", StringComparison.Ordinal)
                ? Json("{\"upload_id\":\"upload\",\"block_size\":\"5242880\",\"parts\":[]}")
                : Json("{\"file_info\":\"opaque\",\"ttl\":300,\"future_response\":42}")));
        using var http = new HttpClient(handler);
        using var client = Client(http);
        var prepared = await client.PrepareC2CMediaAsync("user", new QQBotUploadPrepareRequest
        {
            FileType = 1, FileSize = 100, FileName = "image.png", Md5 = "test-md5", Sha1 = "test-sha1", Md5First10M = "test-md5"
        });
        Assert.AreEqual(5242880L, prepared.BlockSize);
        using (var json = JsonDocument.Parse(handler.Requests.Last().Body!))
            Assert.AreEqual("100", json.RootElement.GetProperty("file_size").GetString());
        var uploaded = await client.UploadC2CMediaAsync("user", new QQBotMediaUploadRequest
        {
            FileType = 1, FileName = "image.png", UploadId = prepared.UploadId,
            AdditionalData = new() { ["future_request"] = JsonSerializer.SerializeToElement("value") }
        });
        Assert.AreEqual("opaque", uploaded.FileInfo);
        Assert.AreEqual(42, uploaded.AdditionalData!["future_response"].GetInt32());
        using var body = JsonDocument.Parse(handler.Requests.Last().Body!);
        Assert.AreEqual("upload", body.RootElement.GetProperty("upload_id").GetString());
        Assert.AreEqual("value", body.RootElement.GetProperty("future_request").GetString());
        Assert.IsFalse(body.RootElement.TryGetProperty("url", out _));
    }

    [TestMethod]
    public async Task CanceledTokenRequestDoesNotPoisonCredentialCache()
    {
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new FakeHandler(async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return Token();
        });
        using var http = new HttpClient(handler);
        using var client = Client(http);
        using var cancellation = new CancellationTokenSource();
        var first = client.GetAccessTokenAsync(cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        Assert.AreEqual("token-test", await client.GetAccessTokenAsync());
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OversizedAndMalformedSuccessfulResponsesAreRejected(bool oversized)
    {
        using var handler = new FakeHandler((request, _) => Task.FromResult(request.Path == "/app/getAppAccessToken" ? Token() : Json(oversized ? new string('x', 2048) : "not-json")));
        using var http = new HttpClient(handler);
        var options = Options(); options.MaximumResponseBytes = 1024;
        using var client = new QQBotClient(http, options);
        await Assert.ThrowsAsync<QQBotApiException>(() => client.GetMeAsync());
    }

    [TestMethod]
    public void OfficialPublicKeyAndIndependentRawBodySignatureVectorsMatch()
    {
        var signature = new QQBotSignature(VectorSecret);
        CollectionAssert.AreEqual(new byte[] { 215, 195, 98, 254, 120, 174, 248, 31, 242, 50, 135, 180, 147, 98, 139, 93, 176, 42, 60, 79, 227, 11, 33, 94, 77, 25, 96, 155, 93, 118, 103, 58 }, signature.GetPublicKey());
        Assert.IsTrue(signature.Verify(VectorTimestamp, Encoding.UTF8.GetBytes(VectorBody), VectorSignature));
        Assert.AreEqual(VectorSignature, signature.Sign(VectorTimestamp, Encoding.UTF8.GetBytes(VectorBody)));
        Assert.IsFalse(signature.Verify(VectorTimestamp, Encoding.UTF8.GetBytes(VectorBody + " "), VectorSignature));
        Assert.IsFalse(signature.Verify(VectorTimestamp, Encoding.UTF8.GetBytes(VectorBody), "not-hex"));
        Assert.IsFalse(signature.Verify(VectorTimestamp, Encoding.UTF8.GetBytes(VectorBody),
            "865ad13a61752ca65e26bde6676459cd36cf1be609375b37bd62af366e1dc25a8dc789ba7f14e017ada3d554c671a911bfdf075ba54835b23391d509579ed002"));
    }

    [TestMethod]
    public void OfficialUnsignedCallbackChallengeVectorMatches()
    {
        var processor = new QQBotWebhookProcessor("11111111", "DG5g3B4j9X2KOErG", VectorClock());
        var result = processor.Process(Encoding.UTF8.GetBytes("{\"d\":{\"plain_token\":\"Arq0D5A61EgUu4OxUvOp\",\"event_ts\":\"1725442341\"},\"op\":13}"), "11111111", null, null);
        Assert.AreEqual(200, result.StatusCode);
        Assert.IsNull(result.Event);
        using var response = JsonDocument.Parse(result.ResponseBody);
        Assert.AreEqual("Arq0D5A61EgUu4OxUvOp", response.RootElement.GetProperty("plain_token").GetString());
        Assert.AreEqual("87befc99c42c651b3aac0278e71ada338433ae26fcb24307bdc5ad38c1adc2d01bcfcadc0842edac85e85205028a1132afe09280305f13aa6909ffc2d652c706", response.RootElement.GetProperty("signature").GetString());
    }

    [TestMethod]
    public void DispatchRequiresCorrectAppIdFreshTimestampAndUnchangedSignedBytes()
    {
        var processor = new QQBotWebhookProcessor("app", VectorSecret, VectorClock());
        var bytes = Encoding.UTF8.GetBytes(VectorBody);
        Assert.AreEqual(200, processor.Process(bytes, "app", VectorTimestamp, VectorSignature).StatusCode);
        Assert.AreEqual(401, processor.Process(bytes, "other-app", VectorTimestamp, VectorSignature).StatusCode);
        Assert.AreEqual(401, processor.Process(bytes, "app", null, null).StatusCode);
        Assert.AreEqual(401, processor.Process(Encoding.UTF8.GetBytes(VectorBody + " "), "app", VectorTimestamp, VectorSignature).StatusCode);
        Assert.AreEqual(401, processor.Process(bytes, "app", "1", VectorSignature).StatusCode);
        Assert.AreEqual(401, processor.Process(bytes, "app", VectorTimestamp, new string('f', 128)).StatusCode);
    }

    [TestMethod]
    public void UnsignedValidationCannotBeUsedToMintDispatchSignatures()
    {
        var processor = new QQBotWebhookProcessor("app", VectorSecret, VectorClock());
        foreach (var token in new[] { VectorBody, " \t" + VectorBody, "[{}]", "token\n" })
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { Op = 13, D = new { PlainToken = token, EventTs = VectorTimestamp } }, QQBotJson.Options);
            Assert.AreEqual(400, processor.Process(bytes, "app", null, null).StatusCode);
        }
        var oversized = new QQBotWebhookProcessor("app", VectorSecret, VectorClock(), new QQBotWebhookOptions { MaximumBodyBytes = 8 });
        Assert.AreEqual(413, oversized.Process(Encoding.UTF8.GetBytes(VectorBody), "app", VectorTimestamp, VectorSignature).StatusCode);
    }

    [TestMethod]
    public void EventsKeepOpaqueOpenIdsReferenceSceneAndFutureDataAfterParsing()
    {
        const string raw = """
        {"op":0,"id":"event","s":9007199254740991,"t":"GROUP_AT_MESSAGE_CREATE","future_envelope":1,"d":{"id":"message","content":"hello","group_openid":"group-openid","author":{"id":"author-id","member_openid":"member-openid","user_openid":"user-openid","username":"name"},"message_scene":{"ext":["msg_idx=REFIDX_1==","ref_msg_idx=REFIDX_0=="]},"message_reference":{"message_id":"reference"},"future_message":{"a":2}}}
        """;
        var envelope = QQBotEvent.Parse(raw);
        var message = envelope.DeserializeData<QQBotIncomingMessage>()!;
        Assert.AreEqual(9007199254740991L, envelope.Sequence);
        Assert.AreEqual(1, envelope.AdditionalData!["future_envelope"].GetInt32());
        Assert.AreEqual("group-openid", message.GroupOpenId);
        Assert.AreEqual("member-openid", message.Author?.MemberOpenId);
        Assert.AreEqual("user-openid", message.Author?.UserOpenId);
        Assert.AreEqual("reference", message.MessageReference?.MessageId);
        Assert.AreEqual("msg_idx=REFIDX_1==", message.MessageScene!.Value.GetProperty("ext")[0].GetString());
        Assert.AreEqual(2, message.AdditionalData!["future_message"].GetProperty("a").GetInt32());
        var unknown = QQBotEvent.Parse("{\"op\":0,\"t\":\"FUTURE_EVENT\",\"d\":{\"new\":true}}");
        Assert.IsTrue(unknown.Data.GetProperty("new").GetBoolean());
    }

    private static QQBotClientOptions Options() => new() { AppId = "app-test", AppSecret = "secret-test" };
    private static QQBotClient Client(HttpClient http, TimeProvider? clock = null) => new(http, Options(), clock);
    private static HttpResponseMessage Token(string token = "token-test") => Json($"{{\"access_token\":\"{token}\",\"expires_in\":\"7200\"}}");
    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static Clock VectorClock() => new(DateTimeOffset.FromUnixTimeSeconds(long.Parse(VectorTimestamp)));

    private sealed record Request(string Method, string Path, string? Authorization, string? Body);
    private sealed class FakeHandler(Func<Request, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        public ConcurrentQueue<Request> Requests { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var captured = new Request(request.Method.Method, request.RequestUri!.AbsolutePath,
                request.Headers.Authorization?.ToString(), request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            Requests.Enqueue(captured);
            return await handler(captured, cancellationToken);
        }
    }

    private sealed class Clock(DateTimeOffset initial) : TimeProvider
    {
        private long _ticks = initial.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
    }
}
