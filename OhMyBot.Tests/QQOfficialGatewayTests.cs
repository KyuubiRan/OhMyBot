using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using OhMyBot.Contracts.Events;
using OhMyBot.Contracts.Grpc;
using OhMyBot.QQBot;
using OhMyBot.QQOfficialGateway;

namespace OhMyBot.Tests;

[TestClass]
public sealed class QQOfficialGatewayTests
{
    [TestMethod]
    public void InvalidWebSocketIntentsFailDuringConfigurationValidation()
    {
        var options = new QQOfficialGatewayOptions
        {
            AppId = "123", AppSecret = "fixture",
            WebSocketEnabled = true,
            WebSocketIntents = QQBotIntents.GuildMessages | QQBotIntents.PublicGuildMessages
        };
        Assert.ThrowsExactly<InvalidOperationException>(options.Validate);
    }
    [TestMethod]
    public void OfficialAddressesIsolateAppsAndConversationKinds()
    {
        var user = QQOfficialAddress.User("12345", "same-id");
        var otherApp = QQOfficialAddress.User("54321", "same-id");
        var group = new QQOfficialAddress(QQOfficialTargetKind.Group, "same-id").ToScopedId("12345");
        Assert.AreNotEqual(user, otherApp);
        Assert.AreNotEqual(user, group);
        Assert.AreNotEqual(user, QQOfficialAddress.GuildUser("12345", "same-id"));
        Assert.IsTrue(QQOfficialAddress.TryParse(user, "12345", out var parsed));
        Assert.AreEqual("same-id", parsed.Id);
        Assert.IsFalse(QQOfficialAddress.TryParse(otherApp, "12345", out _));
        Assert.IsFalse(QQOfficialAddress.TryParse("same-id", "12345", out _));
        Assert.IsFalse(QQOfficialAddress.TryParse("qqbot:12345:guild-user:user", "12345", out _));
        Assert.Throws<ArgumentException>(() => QQOfficialAddress.User("12345", "other:scope"));
    }

    [TestMethod]
    public void FourMessageScenesMapToOpaqueScopedCoreIdentities()
    {
        var h = new Harness();
        foreach (var (type, kind, chatType) in new[]
        {
            ("C2C_MESSAGE_CREATE", QQOfficialTargetKind.User, BotChatType.Private),
            ("GROUP_AT_MESSAGE_CREATE", QQOfficialTargetKind.Group, BotChatType.Group),
            ("AT_MESSAGE_CREATE", QQOfficialTargetKind.Channel, BotChatType.Group),
            ("DIRECT_MESSAGE_CREATE", QQOfficialTargetKind.DirectMessage, BotChatType.Private)
        })
        {
            Assert.IsTrue(h.Mapper.TryMap(Event(type, "/ping"), out var message));
            Assert.AreEqual(kind, message.Target.Kind);
            Assert.AreEqual(chatType, message.ChatType);
            Assert.AreEqual("source-message", message.Message.Id);
            Assert.Contains("qqbot:12345:", message.ChatId);
            Assert.Contains("qqbot:12345:", message.UserId);
        }
        Assert.IsTrue(h.Mapper.TryMap(Event("GROUP_MESSAGE_CREATE", "/ping"), out _));
    }

    [TestMethod]
    [DataRow("C2C_MESSAGE_CREATE", "qqbot:12345:user:private-openid")]
    [DataRow("GROUP_AT_MESSAGE_CREATE", "qqbot:12345:user:member-openid")]
    [DataRow("AT_MESSAGE_CREATE", "qqbot:12345:guild-user:123456")]
    public void MapperUsesTheIdentifierForEachScene(string eventType, string expectedUid)
    {
        var evt = Event(eventType, "/info");
        evt.Data = JsonSerializer.SerializeToElement(new
        {
            id = "message",
            author = new { id = "123456", user_openid = "private-openid", member_openid = "member-openid" },
            group_openid = "group-openid",
            channel_id = "channel-id"
        });
        Assert.IsTrue(new Harness().Mapper.TryMap(evt, out var message));
        Assert.AreEqual(expectedUid, message.UserId);
    }

    [TestMethod]
    public void MapperOnlyRemovesOwnChannelMentionAndIgnoresBotMessages()
    {
        var h = new Harness();
        h.Identity.UserId = "self-bot";
        Assert.IsTrue(h.Mapper.TryMap(Event("AT_MESSAGE_CREATE", "<@!self-bot> /ping"), out var own));
        Assert.AreEqual("/ping", own.Text);
        Assert.IsTrue(h.Mapper.TryMap(Event("AT_MESSAGE_CREATE", "<@!other-user> /ping"), out var other));
        Assert.AreEqual("<@!other-user> /ping", other.Text);
        Assert.IsFalse(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/ping", bot: true), out _));
        Assert.IsFalse(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/ping", user: "self-bot"), out _));
    }

    [TestMethod]
    public async Task RouteAliasesForwardOfficialPlatformAndLeavePermissionDecisionToCore()
    {
        var h = new Harness();
        await h.Gateway.ReloadAsync();
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "!p first second"), out var incoming));
        await h.Gateway.ExecuteAsync(incoming);
        var request = h.Core.Commands.Single();
        Assert.AreEqual(BotPlatform.QqOfficial, request.Platform);
        Assert.AreEqual("qq-official-test", request.BotInstanceId);
        Assert.AreEqual("qqbot:12345:user:user-id", request.ChatId);
        Assert.AreEqual("qqbot:12345:user:user-id", request.UserId);
        Assert.AreEqual("ping", request.Command);
        CollectionAssert.AreEqual(new[] { "first", "second" }, request.Args.ToArray());
        Assert.AreEqual(BotPlatform.QqOfficial, h.Core.LastRoutesRequest!.Platform);
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/legacy"), out var legacy));
        await h.Gateway.ExecuteAsync(legacy);
        Assert.HasCount(1, h.Core.Commands);
    }

    [TestMethod]
    public async Task RouteRefreshDoesNotTrustVersionNumbersReusedAfterCoreRestart()
    {
        var h = new Harness();
        await h.Gateway.ReloadAsync();
        h.Core.RouteCommand = "replacement";
        await h.Gateway.ReloadAsync();
        Assert.AreEqual(0, h.Core.LastRoutesRequest!.CurrentVersion);
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/replacement"), out var request));
        await h.Gateway.ExecuteAsync(request);
        Assert.AreEqual("replacement", h.Core.Commands.Single().Command);
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/ping"), out var removed));
        await h.Gateway.ExecuteAsync(removed);
        Assert.HasCount(1, h.Core.Commands);
    }

    [TestMethod]
    public async Task PrivateBareNumberAndReferencedGroupNumberUseCoreMenuSelection()
    {
        var h = new Harness();
        await h.Handler.HandleAsync(Event("C2C_MESSAGE_CREATE", "2"));
        Assert.AreEqual(string.Empty, h.Core.Selections.Single().ReplyToMessageId);
        Assert.AreEqual(BotPlatform.QqOfficial, h.Core.Selections.Single().Platform);
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", "2"));
        Assert.HasCount(1, h.Core.Selections);
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", "2", referenceMessage: "real-menu-message"));
        Assert.AreEqual("real-menu-message", h.Core.Selections.Last().ReplyToMessageId);
        Assert.AreEqual("qqbot:12345:group:group-id", h.Core.Selections.Last().ChatId);
    }

    [TestMethod]
    public async Task ModernQuotedReferenceResolvesSentIdWithinSameConversation()
    {
        var h = new Harness();
        var groupChat = new QQOfficialAddress(QQOfficialTargetKind.Group, "group-id").ToScopedId(h.Options.AppId);
        h.References.Remember(groupChat, new QQBotMessage { Id = "real-sent-message", ExtInfo = new() { RefIdx = "REFIDX_abc==" } });
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", "1", scene: new { ext = new[] { "ref_msg_idx=REFIDX_abc==", "msg_idx=current==" } }));
        Assert.AreEqual("real-sent-message", h.Core.Selections.Single().ReplyToMessageId);
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", "1", referenceMessage: "REFIDX_abc=="));
        Assert.AreEqual("real-sent-message", h.Core.Selections.Last().ReplyToMessageId);
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", "1", group: "other-group", scene: new { ext = new[] { "ref_msg_idx=REFIDX_abc==" } }));
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", "1", referenceMessage: "REFIDX_unknown=="));
        await h.Handler.HandleAsync(Event("C2C_MESSAGE_CREATE", "1", scene: new { ext = new[] { "ref_msg_idx=REFIDX_unknown==" } }));
        Assert.HasCount(2, h.Core.Selections);
    }

    [TestMethod]
    public async Task ResponsesUseOriginalMessageAndIncreasingSequenceAndBindRealMenuId()
    {
        var h = new Harness();
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/ping"), out var incoming));
        var response = Response(("first", ""), ("second", "menu-token"));
        await h.Sender.SendResponseAsync(incoming, response);
        CollectionAssert.AreEqual(new int?[] { 1, 2 }, h.Api.Sends.Select(s => s.Request.MessageSequence).ToArray());
        Assert.IsTrue(h.Api.Sends.All(s => s.Request.MessageId == "source-message" && s.Target == "user-id"));
        var binding = h.Core.Bindings.Single();
        Assert.AreEqual("sent-2", binding.MessageId);
        Assert.AreEqual("menu-token", binding.MenuToken);
        Assert.AreEqual(BotPlatform.QqOfficial, binding.Platform);
        Assert.AreEqual(incoming.UserId, binding.SenderId);
        Assert.AreEqual(incoming.ChatId, binding.ChatId);
    }

    [TestMethod]
    public async Task LongResponseDoesNotSplitSurrogatePairAndRejectsOverBudgetBeforeSending()
    {
        var h = new Harness();
        h.Options.MessageChunkSize = 128;
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/ping"), out var incoming));
        var text = new string('a', 127) + "😀" + new string('b', 140);
        await h.Sender.SendResponseAsync(incoming, Response((text, "")));
        Assert.AreEqual(text, string.Concat(h.Api.Sends.Select(s => s.Request.Content)));
        Assert.IsTrue(h.Api.Sends.All(s => !char.IsHighSurrogate(s.Request.Content![^1]) && !char.IsLowSurrogate(s.Request.Content![0])));
        h.Api.Sends.Clear();
        await h.Sender.SendResponseAsync(incoming, Response((new string('x', 1000), "menu-token")));
        Assert.HasCount(1, h.Api.Sends);
        Assert.Contains("超过当前会话", h.Api.Sends.Single().Request.Content!);
        Assert.HasCount(0, h.Core.Bindings);
    }

    [TestMethod]
    public async Task FailedSendIsNotRetriedAndNotificationCannotCrossAppScope()
    {
        var h = new Harness();
        h.Api.SendException = new HttpRequestException("simulated transport failure");
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/ping"), out var incoming));
        await Assert.ThrowsAsync<HttpRequestException>(() => h.Sender.SendResponseAsync(incoming, Response(("reply", ""))));
        Assert.HasCount(1, h.Api.Sends);
        h.Api.Sends.Clear();
        await Assert.ThrowsAsync<ArgumentException>(() => h.Sender.SendNotificationAsync("qqbot:54321:user:user-id", ["notice"], null));
        Assert.HasCount(0, h.Api.Sends);
        h.Api.SendException = null;
        await h.Sender.SendNotificationAsync("qqbot:12345:user:user-id", ["notice"], null);
        Assert.IsNull(h.Api.Sends.Single().Request.MessageId);
        Assert.IsNull(h.Api.Sends.Single().Request.MessageSequence);
    }

    [TestMethod]
    [DataRow("C2C_MESSAGE_CREATE", 4)]
    [DataRow("GROUP_AT_MESSAGE_CREATE", 5)]
    public async Task ParallelFragmentsShareMessageSequenceAndTotalReplyBudget(string eventType, int limit)
    {
        var h = new Harness();
        h.Api.SendDelay = TimeSpan.FromMilliseconds(10);
        Assert.IsTrue(h.Mapper.TryMap(Event(eventType, "/ping", scene: new { ext = new[] { "msg_idx=first" } }), out var first));
        Assert.IsTrue(h.Mapper.TryMap(Event(eventType, "/ping", scene: new { ext = new[] { "msg_idx=second" } }), out var second));
        await Task.WhenAll(h.Sender.SendResponseAsync(first, Response(("one", ""), ("two", ""))),
            h.Sender.SendResponseAsync(second, Response(Enumerable.Range(3, limit - 2).Select(i => ("part-" + i, "")).ToArray())));
        await h.Sender.SendResponseAsync(first, Response(("over budget", "")));
        Assert.HasCount(limit, h.Api.Sends);
        CollectionAssert.AreEquivalent(Enumerable.Range(1, limit).Select(i => (int?)i).ToArray(), h.Api.Sends.Select(s => s.Request.MessageSequence).ToArray());
    }

    [TestMethod]
    public async Task AnUncertainSendConsumesItsSequenceAndIsNotReused()
    {
        var h = new Harness();
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/ping"), out var incoming));
        h.Api.SendException = new HttpRequestException("simulated timeout");
        await Assert.ThrowsAsync<HttpRequestException>(() => h.Sender.SendResponseAsync(incoming, Response(("first", ""))));
        h.Api.SendException = null;
        await h.Sender.SendResponseAsync(incoming, Response(("second", "")));
        CollectionAssert.AreEqual(new int?[] { 1, 2 }, h.Api.Sends.Select(s => s.Request.MessageSequence).ToArray());
    }

    [TestMethod]
    public async Task SameConversationProcessesMenuCreationBeforeTheFollowingSelection()
    {
        var h = new Harness();
        await h.Gateway.ReloadAsync();
        h.Core.CommandDelay = TimeSpan.FromMilliseconds(30);
        h.Core.CommandResponse = Response(("menu", "menu-token"));
        var queue = new QQOfficialInboundQueue(h.Options, TimeProvider.System);
        Assert.AreEqual(QQOfficialEnqueueResult.Accepted, queue.TryEnqueue(Event("C2C_MESSAGE_CREATE", "/ping", id: "create-menu")));
        Assert.AreEqual(QQOfficialEnqueueResult.Accepted, queue.TryEnqueue(Event("C2C_MESSAGE_CREATE", "1", id: "select-menu")));
        queue.Complete();
        await Task.WhenAll(Enumerable.Range(0, queue.PartitionCount).Select(async partition =>
        {
            await foreach (var evt in queue.ReadPartitionAsync(partition)) await h.Handler.HandleAsync(evt);
        }));
        Assert.IsTrue(h.Core.SelectedAfterBinding);
        Assert.HasCount(1, h.Core.Bindings);
        Assert.HasCount(1, h.Core.Selections);
    }

    [TestMethod]
    public void QueueAcknowledgesDuplicatesButDoesNotRememberUnacceptedEvents()
    {
        var h = new Harness();
        h.Options.QueueCapacity = 1;
        var queue = new QQOfficialInboundQueue(h.Options, TimeProvider.System);
        var first = Event("C2C_MESSAGE_CREATE", "/ping", id: "first");
        var second = Event("C2C_MESSAGE_CREATE", "/ping", id: "second");
        Assert.AreEqual(QQOfficialEnqueueResult.Accepted, queue.TryEnqueue(first));
        Assert.AreEqual(QQOfficialEnqueueResult.Duplicate, queue.TryEnqueue(first));
        Assert.AreEqual(QQOfficialEnqueueResult.Unavailable, queue.TryEnqueue(second));
        Assert.IsTrue(queue.TryRead(out _));
        Assert.AreEqual(QQOfficialEnqueueResult.Accepted, queue.TryEnqueue(second));
        queue.Complete();
        Assert.AreEqual(QQOfficialEnqueueResult.Unavailable, queue.TryEnqueue(first));
    }

    [TestMethod]
    public void ParallelMessageIndexesAreNotDroppedAsDuplicates()
    {
        var h = new Harness();
        var queue = new QQOfficialInboundQueue(h.Options, TimeProvider.System);
        var one = Event("C2C_MESSAGE_CREATE", "/ping", scene: new { ext = new[] { "msg_idx=one==" } });
        var two = Event("C2C_MESSAGE_CREATE", "/ping", scene: new { ext = new[] { "msg_idx=two==" } });
        Assert.AreEqual(QQOfficialEnqueueResult.Accepted, queue.TryEnqueue(one));
        Assert.AreEqual(QQOfficialEnqueueResult.Accepted, queue.TryEnqueue(two));
        Assert.AreEqual(QQOfficialEnqueueResult.Duplicate, queue.TryEnqueue(one));
    }

    [TestMethod]
    public void QueueCapacityIsSharedAcrossConversationPartitions()
    {
        var h = new Harness();
        h.Options.QueueCapacity = 2;
        var queue = new QQOfficialInboundQueue(h.Options, TimeProvider.System);
        Assert.AreEqual(QQOfficialEnqueueResult.Accepted, queue.TryEnqueue(Event("GROUP_AT_MESSAGE_CREATE", "/ping", id: "one", group: "one")));
        Assert.AreEqual(QQOfficialEnqueueResult.Accepted, queue.TryEnqueue(Event("GROUP_AT_MESSAGE_CREATE", "/ping", id: "two", group: "two")));
        Assert.AreEqual(QQOfficialEnqueueResult.Unavailable, queue.TryEnqueue(Event("GROUP_AT_MESSAGE_CREATE", "/ping", id: "three", group: "three")));
        Assert.IsTrue(queue.TryRead(out _));
        Assert.AreEqual(QQOfficialEnqueueResult.Accepted, queue.TryEnqueue(Event("GROUP_AT_MESSAGE_CREATE", "/ping", id: "three", group: "three")));
    }

    [TestMethod]
    public async Task WebhookRejectsInvalidSignaturesAndOnlyAcknowledgesAcceptedQueueItems()
    {
        var h = new Harness();
        h.Options.QueueCapacity = 1;
        var queue = new QQOfficialInboundQueue(h.Options, TimeProvider.System);
        var processor = new QQBotWebhookProcessor(h.Options.AppId, "gateway-test-fixture");
        var first = Event("C2C_MESSAGE_CREATE", "/ping", id: "first");
        var second = Event("C2C_MESSAGE_CREATE", "/ping", id: "second");
        var invalid = Request(first, h.Options.AppId, validSignature: false);
        Assert.AreEqual(401, Status(await QQOfficialWebhookEndpoint.HandleAsync(invalid, processor, queue, h.Options)));
        Assert.IsFalse(queue.TryRead(out _));
        Assert.AreEqual(200, Status(await QQOfficialWebhookEndpoint.HandleAsync(Request(first, h.Options.AppId), processor, queue, h.Options)));
        Assert.AreEqual(200, Status(await QQOfficialWebhookEndpoint.HandleAsync(Request(first, h.Options.AppId), processor, queue, h.Options)));
        Assert.AreEqual(503, Status(await QQOfficialWebhookEndpoint.HandleAsync(Request(second, h.Options.AppId), processor, queue, h.Options)));
        Assert.IsTrue(queue.TryRead(out _));
        Assert.AreEqual(200, Status(await QQOfficialWebhookEndpoint.HandleAsync(Request(second, h.Options.AppId), processor, queue, h.Options)));
    }

    [TestMethod]
    public async Task AddressValidationDoesNotEnterQueueAndOversizedBodiesAreRejected()
    {
        var h = new Harness();
        var queue = new QQOfficialInboundQueue(h.Options, TimeProvider.System);
        var processor = new QQBotWebhookProcessor(h.Options.AppId, "gateway-test-fixture");
        var challenge = new DefaultHttpContext().Request;
        challenge.Headers["X-Bot-Appid"] = h.Options.AppId;
        challenge.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
        {
            op = 13, d = new { plain_token = "test-address-challenge", event_ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString() }
        }));
        Assert.AreEqual(200, Status(await QQOfficialWebhookEndpoint.HandleAsync(challenge, processor, queue, h.Options)));
        Assert.IsFalse(queue.TryRead(out _));
        var oversized = new DefaultHttpContext().Request;
        oversized.ContentLength = h.Options.MaxWebhookBodyBytes + 1L;
        Assert.AreEqual(413, Status(await QQOfficialWebhookEndpoint.HandleAsync(oversized, processor, queue, h.Options)));
    }

    [TestMethod]
    public async Task NativeKeyboardPreservesRowsPayloadsAndUsesMarkdownWithoutNumberedDuplicate()
    {
        var h = new Harness();
        Assert.IsTrue(h.Mapper.TryMap(Event("GROUP_AT_MESSAGE_CREATE", "/ping"), out var incoming));
        var message = NativeMessage();
        await h.Sender.SendResponseAsync(incoming, new() { Qq = new() { Messages = { message } } });
        var request = h.Api.Sends.Single().Request;
        Assert.AreEqual(2, request.MessageType);
        Assert.IsNull(request.Content);
        Assert.AreEqual("正文", request.Markdown!.Content);
        Assert.AreEqual(3, request.Keyboard!.Content!.Rows.Count);
        CollectionAssert.AreEqual(new[] { 5, 5, 2 }, request.Keyboard.Content.Rows.Select(r => r.Buttons.Count).ToArray());
        CollectionAssert.AreEqual(message.ButtonRows.SelectMany(r => r.Buttons).Select(b => b.Payload).ToArray(),
            request.Keyboard.Content.Rows.SelectMany(r => r.Buttons).Select(b => b.Action!.Data).ToArray());
        Assert.IsTrue(request.Keyboard.Content.Rows.SelectMany(r => r.Buttons).All(b => b.Action is { Type: 1, Permission.Type: 2 }));
        Assert.AreEqual("menu-token", h.Core.Bindings.Single().MenuToken);
        Assert.DoesNotContain("编号菜单", request.Markdown.Content!);
    }

    [TestMethod]
    public async Task NativeKeyboardKeepsPanelTitlesAndAccountStatesLiteral()
    {
        var h = new Harness();
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/kuro autosign"), out var incoming));
        var message = NativeMessage();
        message.Text = "[库街区-自动签到]\n点击账号进入设置：\n[开] #1 测试账号\n[关] #2 备用\n如需管理签到结果的消息推送，请使用 /notify";
        message.ButtonRows[0].Buttons[0].Text = "[开] 测试 #1";

        await h.Sender.SendResponseAsync(incoming, new() { Qq = new() { Messages = { message } } });

        var request = h.Api.Sends.Single().Request;
        Assert.AreEqual(message.Text, request.Markdown!.Content);
        Assert.AreEqual("[开] 测试 #1", request.Keyboard!.Content!.Rows[0].Buttons[0].RenderData!.Label);
    }

    [TestMethod]
    [DataRow("[米游社-自动签到 - 游戏角色]\n[开] #2 测试 [国服]")]
    [DataRow("[森空岛-自动签到]\n[关] 游戏/角色 (Lv.10)")]
    [DataRow("[消息订阅 · 自动签到]\n当前已启用：账号 [1]")]
    [DataRow("[任务详情]\n名称：example.daily-sign\n上次执行：2026-12-13 12:30:00")]
    public async Task InteractionPanelsPreserveLiteralTitlesAndInlinePunctuation(string text)
    {
        var h = new Harness();
        var message = NativeMessage();
        message.Text = text;
        h.Core.CallbackResponse = new() { Qq = new() { Messages = { message } } };

        await h.Handler.HandleAsync(Interaction("group", 1));

        var request = h.Api.Sends.Single().Request;
        Assert.AreEqual(text, request.Markdown!.Content);
        Assert.IsNotNull(request.Keyboard);
    }

    [TestMethod]
    public async Task NativeKeyboardKeepsMarkdownSyntaxInDynamicTextInert()
    {
        var h = new Harness();
        Assert.IsTrue(h.Mapper.TryMap(Event("GROUP_AT_MESSAGE_CREATE", "/info"), out var incoming));
        var message = NativeMessage();
        message.Text = "# 标题\n  - [名字](url)\n12. ![图片](url)\n*昵称* <qqbot-at-everyone />\\目录";
        await h.Sender.SendResponseAsync(incoming, new() { Qq = new() { Messages = { message } } });
        var content = h.Api.Sends.Single().Request.Markdown!.Content!;
        Assert.Contains(@"\# 标题", content);
        Assert.Contains(@"\- [名字]\(url)", content);
        Assert.Contains(@"12\. ![图片]\(url)", content);
        Assert.Contains(@"\*昵称\*", content);
        Assert.DoesNotContain("<qqbot-at-everyone />", content);
        Assert.Contains(@"\\目录", content);
    }

    [TestMethod]
    [DataRow("c2c", 2, "C2C_MESSAGE_CREATE", QQOfficialTargetKind.User, "user-id")]
    [DataRow("group", 1, "GROUP_AT_MESSAGE_CREATE", QQOfficialTargetKind.Group, "group-id")]
    public async Task ReplacingAnOlderPanelRecallsOnlyThatPanelAfterDelivery(
        string scene, int chatType, string eventType, QQOfficialTargetKind kind, string target)
    {
        var h = new Harness();
        h.Options.RecallReplacedPanels = true;
        await h.Gateway.ReloadAsync();
        h.Core.CommandResponse = Panel("first", "sibling");
        await h.Handler.HandleAsync(Event(eventType, "/ping", id: "request1"));
        h.Core.CommandResponse = Panel("unrelated");
        await h.Handler.HandleAsync(Event(eventType, "/ping", id: "request2"));
        Assert.HasCount(0, h.Api.Recalls);

        h.Core.CallbackResponse = Panel("next");
        await h.Handler.HandleAsync(Interaction(scene, chatType, id: "a", payload: "first"));
        Assert.AreEqual((kind, target, "sent-1", 3), h.Api.Recalls.Single());
        Assert.AreEqual("sent-3", h.Core.Bindings.Last().MessageId);
        Assert.AreEqual("INTERACTION_CREATE:a", h.Api.Sends.Last().Request.EventId);
        Assert.IsNull(h.Api.Sends.Last().Request.MessageId);

        h.Core.CallbackResponse = Panel("again");
        await h.Handler.HandleAsync(Interaction(scene, chatType, id: "b", payload: "next", messageId: "sent-3"));
        Assert.AreEqual((kind, target, "sent-3", 4), h.Api.Recalls.Last());
        h.Core.CallbackResponse = Panel("another");
        await h.Handler.HandleAsync(Interaction(scene, chatType, id: "c", payload: "sibling"));
        Assert.HasCount(2, h.Api.Recalls);
    }

    [TestMethod]
    public async Task PanelRecallIsOptInAndExpiresAtTwoMinutes()
    {
        var clock = new Clock();
        var h = new Harness(clock);
        await h.Gateway.ReloadAsync();
        h.Core.CommandResponse = Panel("original");
        await h.Handler.HandleAsync(Event("C2C_MESSAGE_CREATE", "/ping"));
        h.Core.CallbackResponse = Panel("disabled");
        await h.Handler.HandleAsync(Interaction("c2c", 2, payload: "original", messageId: "sent-1"));
        Assert.HasCount(0, h.Api.Recalls);

        h.Options.RecallReplacedPanels = true;
        await h.Handler.HandleAsync(Event("C2C_MESSAGE_CREATE", "/ping", id: "fresh"));
        clock.Now += TimeSpan.FromMinutes(2);
        h.Core.CallbackResponse = Panel("fresh");
        await h.Handler.HandleAsync(Interaction("c2c", 2, id: "expired", payload: "original", messageId: "sent-3"));
        Assert.HasCount(0, h.Api.Recalls);
        clock.Now += TimeSpan.FromSeconds(119);
        h.Core.CallbackResponse = Panel("last");
        await h.Handler.HandleAsync(Interaction("c2c", 2, id: "valid", payload: "fresh"));
        Assert.AreEqual("sent-4", h.Api.Recalls.Single().MessageId);
    }

    [TestMethod]
    public async Task GroupRecallRejectsWrongUserChatMessagePayloadAndQuickMenu()
    {
        var h = new Harness();
        h.Options.RecallReplacedPanels = true;
        await h.Gateway.ReloadAsync();
        h.Core.CommandResponse = Panel("original");
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", "/ping"));
        foreach (var evt in new[]
        {
            Interaction("group", 1, "member", member: "other", payload: "original"),
            Interaction("group", 1, "room", group: "other", payload: "original"),
            Interaction("group", 1, "wrong-id", messageId: "other-message", payload: "original"),
            Interaction("group", 1, "unknown", messageId: "sent-1", payload: "unknown"),
            Interaction("group", 1, "menu", type: 12, payload: "original")
        })
        {
            h.Core.CallbackResponse = Panel("new-" + evt.Id);
            await h.Handler.HandleAsync(evt);
        }
        Assert.HasCount(0, h.Api.Recalls);
        h.Core.CallbackResponse = Panel("valid");
        await h.Handler.HandleAsync(Interaction("group", 1, "correct", payload: "original"));
        Assert.AreEqual("sent-1", h.Api.Recalls.Single().MessageId);
    }

    [TestMethod]
    public async Task ResultsNotificationsAndErrorsNeverCausePanelRecall()
    {
        var h = new Harness();
        h.Options.RecallReplacedPanels = true;
        await h.Gateway.ReloadAsync();
        h.Core.CommandResponse = Panel("plain", "error", "numbered");
        await h.Handler.HandleAsync(Event("C2C_MESSAGE_CREATE", "/ping"));
        h.Core.CallbackResponse = Response(("签到成功", ""));
        await h.Handler.HandleAsync(Interaction("c2c", 2, "result", payload: "plain"));
        h.Core.CallbackResponse = Panel("failed");
        h.Core.CallbackResponse.Code = 1;
        await h.Handler.HandleAsync(Interaction("c2c", 2, "failed", payload: "error"));
        h.Options.KeyboardMode = QQOfficialKeyboardMode.Numbered;
        h.Core.CallbackResponse = Panel("fallback");
        await h.Handler.HandleAsync(Interaction("c2c", 2, "fallback", payload: "numbered"));
        h.Options.KeyboardMode = QQOfficialKeyboardMode.Native;
        await h.Sender.SendNotificationAsync(BotNotificationEvent.Create(BotPlatform.QqOfficial, h.Options.BotInstanceId,
            "qqbot:12345:user:user-id", ["通知"], DateTimeOffset.UtcNow, ["token"],
            [new BotNotificationKeyboard([new([new("打开", "notification")])])]));
        h.Core.CallbackResponse = Panel("new");
        await h.Handler.HandleAsync(Interaction("c2c", 2, "open", payload: "notification", messageId: "sent-5"));
        Assert.HasCount(6, h.Api.Sends);
        Assert.HasCount(0, h.Api.Recalls);
    }

    [TestMethod]
    public async Task OnlyFullySentAndBoundPanelsCanReplaceThePreviousOne()
    {
        var h = new Harness();
        h.Options.RecallReplacedPanels = true;
        await h.Gateway.ReloadAsync();
        h.Core.CommandResponse = Panel("send", "bind", "success");
        await h.Handler.HandleAsync(Event("C2C_MESSAGE_CREATE", "/ping"));
        h.Core.CallbackResponse = Panel("one");
        h.Core.CallbackResponse.Qq.Messages.Add(Panel("two").Qq.Messages.Single());
        h.Api.SendException = new HttpRequestException("fixture");
        h.Api.FailSendNumber = 3;
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            h.Handler.HandleAsync(Interaction("c2c", 2, "partial", payload: "send")));
        h.Core.BindSucceeds = false;
        h.Core.CallbackResponse = Panel("unbound");
        await h.Handler.HandleAsync(Interaction("c2c", 2, "unbound", payload: "bind"));
        Assert.HasCount(0, h.Api.Recalls);
        h.Core.BindSucceeds = true;
        h.Core.CallbackResponse = Panel("final");
        await h.Handler.HandleAsync(Interaction("c2c", 2, "bound", payload: "success"));
        Assert.AreEqual("sent-1", h.Api.Recalls.Single().MessageId);
    }

    [TestMethod]
    public async Task FailedRecallDoesNotReplaySendOrPreventNextReplacement()
    {
        var h = new Harness();
        h.Options.RecallReplacedPanels = true;
        await h.Gateway.ReloadAsync();
        h.Core.CommandResponse = Panel("first");
        await h.Handler.HandleAsync(Event("C2C_MESSAGE_CREATE", "/ping"));
        h.Core.CallbackResponse = Panel("next");
        h.Api.RecallException = new QQBotApiException(System.Net.HttpStatusCode.BadRequest, 40064004);
        await h.Handler.HandleAsync(Interaction("c2c", 2, "a", payload: "first"));
        Assert.HasCount(2, h.Api.Sends);
        Assert.HasCount(1, h.Api.Recalls);
        h.Api.RecallException = null;
        h.Core.CallbackResponse = Panel("last");
        await h.Handler.HandleAsync(Interaction("c2c", 2, "b", payload: "next"));
        Assert.HasCount(3, h.Api.Sends);
        Assert.AreEqual("sent-2", h.Api.Recalls.Last().MessageId);
    }

    private static CommandResponse Panel(params string[] payloads)
    {
        var panel = Response(("面板", "menu-" + payloads[0]));
        panel.Qq.Messages[0].ButtonRows.Add(new ResponseButtonRow
        {
            Buttons = { payloads.Select(p => new ResponseButton { Text = "选项", Payload = p }) }
        });
        return panel;
    }

    [TestMethod]
    public async Task ExplicitNumberedModeUsesCompleteFallbackAndStillBindsMenu()
    {
        var h = new Harness();
        h.Options.KeyboardMode = QQOfficialKeyboardMode.Numbered;
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/ping"), out var incoming));
        await h.Sender.SendResponseAsync(incoming, new() { Qq = new() { Messages = { NativeMessage() } } });
        var request = h.Api.Sends.Single().Request;
        Assert.AreEqual("编号菜单全文：1-12", request.Content);
        Assert.IsNull(request.Keyboard);
        Assert.IsNull(request.Markdown);
        Assert.HasCount(1, h.Core.Bindings);
    }

    [TestMethod]
    public async Task NativePermissionFailureIsNotRetriedAsNumberedMessage()
    {
        var h = new Harness();
        h.Api.SendException = new HttpRequestException("fixture permission failure");
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/ping"), out var incoming));
        await Assert.ThrowsAsync<HttpRequestException>(() => h.Sender.SendResponseAsync(incoming, new() { Qq = new() { Messages = { NativeMessage() } } }));
        Assert.HasCount(1, h.Api.Sends);
        Assert.AreEqual(2, h.Api.Sends.Single().Request.MessageType);
        Assert.AreEqual(QQOfficialKeyboardMode.Native, h.Options.KeyboardMode);
    }

    [TestMethod]
    public async Task IllegalOversizedKeyboardFailsBeforePostAndUnicodeLabelsRemainIntact()
    {
        var h = new Harness();
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/ping"), out var incoming));
        var message = NativeMessage();
        message.ButtonRows[0].Buttons.Add(new ResponseButton { Text = "six", Payload = "six" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Sender.SendResponseAsync(incoming, new() { Qq = new() { Messages = { message } } }));
        Assert.HasCount(0, h.Api.Sends);
        message = NativeMessage();
        var longLabel = string.Concat(Enumerable.Repeat("👨‍👩‍👧‍👦", 3));
        message.ButtonRows[0].Buttons[0].Text = longLabel;
        await h.Sender.SendResponseAsync(incoming, new() { Qq = new() { Messages = { message } } });
        var button = h.Api.Sends.Single().Request.Keyboard!.Content!.Rows[0].Buttons[0];
        Assert.AreEqual("👨‍👩‍👧‍👦…", button.RenderData!.Label);
        Assert.IsTrue(button.RenderData.Label!.EnumerateRunes().Count() <= 10);
        Assert.AreEqual("payload-1", button.Action!.Data);
    }

    [TestMethod]
    [DataRow("c2c", 2, "qqbot:12345:user:user-id", "qqbot:12345:user:user-id")]
    [DataRow("group", 1, "qqbot:12345:group:group-id", "qqbot:12345:user:user-id")]
    [DataRow("guild", 0, "qqbot:12345:channel:channel-id", "qqbot:12345:guild-user:user-id")]
    public async Task InteractionUsesOpaqueCallbackAndEventIdWithoutInventingSourceMessage(string scene, int chatType, string chatId, string userId)
    {
        var h = new Harness();
        h.Core.CallbackResponse = Response(("callback reply", ""));
        await h.Handler.HandleAsync(Interaction(scene, chatType));
        var callback = h.Core.Callbacks.Single();
        Assert.AreEqual(BotPlatform.QqOfficial, callback.Platform);
        Assert.AreEqual("qq-official-test", callback.BotInstanceId);
        Assert.AreEqual(chatId, callback.ChatId);
        Assert.AreEqual(userId, callback.UserId);
        Assert.AreEqual("opaque:signed:payload", callback.Payload);
        Assert.AreEqual("INTERACTION_CREATE:interaction-id", callback.CallbackQueryId);
        Assert.AreEqual(string.Empty, callback.MessageId);
        Assert.AreEqual("interaction-id", h.Api.Acknowledgements.Single().Id);
        var request = h.Api.Sends.Single().Request;
        Assert.AreEqual("INTERACTION_CREATE:interaction-id", request.EventId);
        Assert.IsNull(request.MessageId);
        Assert.AreEqual(1, request.MessageSequence);
    }

    [TestMethod]
    public async Task InteractionAcknowledgementStartsBeforeSlowCoreAndIsAttemptedOnceAfterUncertainFailure()
    {
        var h = new Harness();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Core.CallbackWait = completion.Task;
        h.Api.AcknowledgementException = new HttpRequestException("fixture uncertain result");
        var evt = Interaction("c2c", 2, type: 12);
        var processing = h.Handler.HandleAsync(evt);
        Assert.IsFalse(processing.IsCompleted);
        Assert.HasCount(1, h.Api.Acknowledgements);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => h.Acknowledger.BeginAsync(evt)));
        Assert.HasCount(1, h.Api.Acknowledgements);
        completion.SetResult();
        await processing;
    }

    [TestMethod]
    public async Task CrossAppUnsupportedAndInconsistentInteractionsCannotExecuteCallbacks()
    {
        var h = new Harness();
        foreach (var evt in new[] { Interaction("c2c", 2, app: "54321"), Interaction("c2c", 2, type: 13), Interaction("group", 2) })
            await h.Handler.HandleAsync(evt);
        Assert.HasCount(0, h.Core.Callbacks);
        Assert.HasCount(0, h.Api.Sends);
        Assert.HasCount(0, h.Api.Acknowledgements);
    }

    [TestMethod]
    public async Task WebhookAcknowledgesAcceptedInteractionImmediatelyAndDeduplicatesBeforeCoreQueue()
    {
        var h = new Harness();
        h.Options.QueueCapacity = 1;
        var queue = new QQOfficialInboundQueue(h.Options, TimeProvider.System, h.References);
        var processor = new QQBotWebhookProcessor(h.Options.AppId, "gateway-test-fixture");
        var first = Interaction("c2c", 2);
        var second = Interaction("c2c", 2, id: "second");
        Assert.AreEqual(200, Status(await QQOfficialWebhookEndpoint.HandleAsync(Request(first, h.Options.AppId), processor, queue, h.Options, acknowledger: h.Acknowledger)));
        Assert.HasCount(1, h.Api.Acknowledgements);
        Assert.HasCount(0, h.Core.Callbacks);
        Assert.AreEqual(200, Status(await QQOfficialWebhookEndpoint.HandleAsync(Request(first, h.Options.AppId), processor, queue, h.Options, acknowledger: h.Acknowledger)));
        Assert.HasCount(1, h.Api.Acknowledgements);
        Assert.AreEqual(503, Status(await QQOfficialWebhookEndpoint.HandleAsync(Request(second, h.Options.AppId), processor, queue, h.Options, acknowledger: h.Acknowledger)));
        Assert.HasCount(1, h.Api.Acknowledgements);
        Assert.IsTrue(queue.TryRead(out var accepted));
        await h.Handler.HandleAsync(accepted);
        Assert.HasCount(1, h.Core.Callbacks);
        Assert.AreEqual(200, Status(await QQOfficialWebhookEndpoint.HandleAsync(Request(second, h.Options.AppId), processor, queue, h.Options, acknowledger: h.Acknowledger)));
        Assert.HasCount(2, h.Api.Acknowledgements);
    }

    [TestMethod]
    public async Task CommandsAndFollowingCallbacksShareConversationOrder()
    {
        var h = new Harness();
        await h.Gateway.ReloadAsync();
        h.Core.CommandDelay = TimeSpan.FromMilliseconds(30);
        var queue = new QQOfficialInboundQueue(h.Options, TimeProvider.System, h.References);
        queue.TryEnqueue(Event("C2C_MESSAGE_CREATE", "/ping"));
        queue.TryEnqueue(Interaction("c2c", 2));
        queue.Complete();
        await Task.WhenAll(Enumerable.Range(0, queue.PartitionCount).Select(async partition =>
        {
            await foreach (var evt in queue.ReadPartitionAsync(partition)) await h.Handler.HandleAsync(evt);
        }));
        Assert.IsTrue(h.Core.CallbackAfterCommandCompleted);
        Assert.HasCount(1, h.Core.Callbacks);
    }

    [TestMethod]
    public async Task GuildPrivateInteractionRestoresOriginalTargetAndChecksChannelAndGuild()
    {
        var h = new Harness();
        var target = new QQOfficialAddress(QQOfficialTargetKind.DirectMessage, "guild-id");
        h.References.Remember(target.ToScopedId(h.Options.AppId), new QQBotMessage { Id = "original-menu" }, target, "dms-channel");
        var evt = Interaction("guild", 0, messageId: "original-menu", channel: "dms-channel");
        Assert.IsTrue(QQOfficialInteraction.TryMap(evt, h.Options, h.References, out var mapped));
        Assert.AreEqual(target, mapped.Target);
        Assert.AreEqual(BotChatType.Private, mapped.ChatType);
        h.Core.CallbackResponse = Response(("reply", ""));
        await h.Handler.HandleAsync(evt);
        Assert.AreEqual(QQOfficialTargetKind.DirectMessage, h.Api.Sends.Single().Kind);
        Assert.AreEqual("guild-id", h.Api.Sends.Single().Target);
        Assert.AreEqual("original-menu", h.Core.Callbacks.Single().MessageId);
        Assert.IsNull(h.Api.Sends.Single().Request.MessageId);
        Assert.IsTrue(QQOfficialInteraction.TryMap(Interaction("guild", 0, messageId: "original-menu", channel: "other-channel"), h.Options, h.References, out var other));
        Assert.AreEqual(QQOfficialTargetKind.Channel, other.Target.Kind);
    }

    [TestMethod]
    public async Task NativeNotificationsPreserveKeyboardAndNumberedFallbackWhileProgressSendsOnce()
    {
        var h = new Harness();
        var notification = BotNotificationEvent.Create(BotPlatform.QqOfficial, h.Options.BotInstanceId, "qqbot:12345:user:user-id", ["[消息订阅]"], DateTimeOffset.UtcNow,
            ["menu-token"], [new BotNotificationKeyboard([new([new("A", "opaque-a"), new("B", "opaque-b")]), new([new("C", "opaque-c")])])], ["编号全文"]);
        await h.Sender.SendNotificationAsync(notification);
        Assert.AreEqual("[消息订阅]", h.Api.Sends.Single().Request.Markdown!.Content);
        Assert.AreEqual(2, h.Api.Sends.Single().Request.Keyboard!.Content!.Rows.Count);
        Assert.IsNull(h.Api.Sends.Single().Request.EventId);
        Assert.IsNull(h.Api.Sends.Single().Request.MessageId);
        h.Options.KeyboardMode = QQOfficialKeyboardMode.Numbered;
        await h.Sender.SendNotificationAsync(notification);
        Assert.AreEqual("编号全文", h.Api.Sends.Last().Request.Content);
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/ping"), out var source));
        h.References.RememberIncoming(source);
        var progress = BotNotificationEvent.Progress(BotPlatform.QqOfficial, h.Options.BotInstanceId, notification.ChatId, "处理中", "command-progress:fixture", null, DateTimeOffset.UtcNow)
            with { SourceMessageId = source.Message.Id };
        await h.Sender.SendNotificationAsync(progress);
        await h.Sender.SendNotificationAsync(progress with { Messages = ["更新进度"] });
        Assert.HasCount(3, h.Api.Sends);
        Assert.AreEqual(source.Message.Id, h.Api.Sends.Last().Request.MessageId);
        Assert.AreEqual(1, h.Api.Sends.Last().Request.MessageSequence);
    }

    [TestMethod]
    public async Task OrdinaryMessagesRecordProfilesWithDedupAndReloadRemainsAvailable()
    {
        var h = new Harness();
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", "ordinary text", id: "one"));
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", "another ordinary text", id: "two"));
        Assert.HasCount(1, h.Core.Profiles);
        Assert.AreEqual("qqbot:12345:user:user-id", h.Core.Profiles.Single().Uid);
        Assert.HasCount(0, h.Core.Commands);
        await h.Handler.HandleAsync(Event("C2C_MESSAGE_CREATE", "/reload", id: "reload"));
        Assert.AreEqual("Reloaded 1 routes.", h.Api.Sends.Single().Request.Content);
        Assert.AreEqual(0, h.Core.LastRoutesRequest!.CurrentVersion);
        Assert.HasCount(0, h.Core.Commands);
        await h.Gateway.RecordSelfProfileAsync(new QQBotUser { Id = "bot-id", Username = "bot name" });
        await h.Gateway.RecordSelfProfileAsync(new QQBotUser { Id = "bot-id", Username = "bot name" });
        Assert.HasCount(2, h.Core.Profiles);
        Assert.AreEqual("qqbot:12345:guild-user:bot-id", h.Core.Profiles.Last().Uid);
    }

    [TestMethod]
    [DataRow("setpriv")]
    [DataRow("info")]
    public async Task GroupCommandUsesOnlyTheMemberConfirmedByTheMentionList(string command)
    {
        var h = new Harness();
        h.Core.RouteCommand = command;
        await h.Gateway.ReloadAsync();
        var member = new { id = "other-id", member_openid = "member-id", scope = "single", member_nickname = "成员" };
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", $"/{command} <@member-id>",
            mentions: new object[] { new { id = "self", is_you = true }, member }));
        var request = h.Core.Commands.Single();
        Assert.AreEqual("qqbot:12345:user:member-id", request.Args.Single());
        Assert.IsTrue(h.Core.Profiles.Any(p => p.Uid == request.Args[0] && p.Nickname == "成员"));

        await h.Handler.HandleAsync(Event("GROUP_MESSAGE_CREATE", $"/{command} <@forged>", mentions: new[] { member }));
        Assert.AreEqual("<@forged>", h.Core.Commands.Last().Args.Single());
        await h.Handler.HandleAsync(Event("GROUP_MESSAGE_CREATE", $"/{command} 123456", mentions: new[] { member }));
        Assert.AreEqual("123456", h.Core.Commands.Last().Args.Single());
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", $"/{command}", mentions: new[] { member, member with { member_openid = "second" } }));
        Assert.AreEqual(string.Empty, h.Core.Commands.Last().ReplyToUserId);
        await h.Handler.HandleAsync(Event("GROUP_MESSAGE_CREATE", $"/{command} <@all>", mentions: new[] { new { id = "all", scope = "all" } }));
        Assert.AreEqual(string.Empty, h.Core.Commands.Last().ReplyToUserId);
        Assert.HasCount(2, h.Core.Profiles);
    }

    [TestMethod]
    public async Task ReplyAuthorUsesScopedSeenMessageAndCannotCrossConversations()
    {
        var h = new Harness();
        await h.Gateway.ReloadAsync();
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", "ordinary text", id: "target-message", user: "target-user"));
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", "/ping", referenceMessage: "target-message", id: "command"));
        Assert.AreEqual("qqbot:12345:user:target-user", h.Core.Commands.Single().ReplyToUserId);
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", "/ping", referenceMessage: "target-message", group: "other-group", id: "other-command"));
        Assert.AreEqual(string.Empty, h.Core.Commands.Last().ReplyToUserId);
        await h.Handler.HandleAsync(Event("GROUP_AT_MESSAGE_CREATE", "/ping", referenceMessage: "target-message", id: "mentioned-command",
            mentions: new[] { new { id = "mention-user", member_openid = "mention-user" } }));
        Assert.AreEqual("qqbot:12345:user:mention-user", h.Core.Commands.Last().ReplyToUserId);
    }

    [TestMethod]
    public async Task FastGuildPrivateClickUsesSeenConversationBeforeSendResponseContainsMessageId()
    {
        var h = new Harness();
        Assert.IsTrue(h.Mapper.TryMap(Event("DIRECT_MESSAGE_CREATE", "/ping"), out var original));
        h.References.RememberIncoming(original);
        Assert.IsTrue(QQOfficialInteraction.TryMap(Interaction("guild", 0), h.Options, h.References, out var interaction));
        Assert.AreEqual(QQOfficialTargetKind.DirectMessage, interaction.Target.Kind);
        Assert.AreEqual(original.ChatId, interaction.ChatId);
        Assert.IsTrue(QQOfficialInteraction.TryMap(Interaction("guild", 0, channel: "other-channel"), h.Options, h.References, out var other));
        Assert.AreEqual(QQOfficialTargetKind.Channel, other.Target.Kind);
        await h.Handler.HandleAsync(Interaction("guild", 0));
        Assert.AreEqual(original.ChatId, h.Core.Callbacks.Single().ChatId);
    }

    [TestMethod]
    public async Task InteractionWithoutOuterEventIdIsAcknowledgedWithoutGuessingPassiveReplySource()
    {
        var h = new Harness();
        var evt = QQBotEvent.Parse(JsonSerializer.Serialize(new { op = 0, t = "INTERACTION_CREATE", d = Interaction("c2c", 2).Data }));
        Assert.IsFalse(QQOfficialInteraction.TryMap(evt, h.Options, h.References, out _));
        await h.Acknowledger.BeginAsync(evt);
        await h.Handler.HandleAsync(evt);
        Assert.HasCount(1, h.Api.Acknowledgements);
        Assert.AreEqual("interaction-id", h.Api.Acknowledgements.Single().Id);
        Assert.HasCount(0, h.Api.Sends);
        Assert.HasCount(0, h.Core.Callbacks);
    }

    [TestMethod]
    public async Task ParallelProgressSharesExactSourceBudgetAndLeavesRoomForFinalResponse()
    {
        var h = new Harness();
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/ping"), out var source));
        h.References.RememberIncoming(source);
        var progress = BotNotificationEvent.Progress(BotPlatform.QqOfficial, h.Options.BotInstanceId, source.ChatId, "处理中", "command-progress:fixture", null, DateTimeOffset.UtcNow)
            with { SourceMessageId = source.Message.Id };
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => h.Sender.SendNotificationAsync(progress with { MessageKey = "command-progress:" + i })));
        Assert.HasCount(1, h.Api.Sends);
        await h.Sender.SendResponseAsync(source, Response(("final one", ""), ("final two", ""), ("final three", "")));
        Assert.HasCount(4, h.Api.Sends);
        CollectionAssert.AreEqual(new int?[] { 1, 2, 3, 4 }, h.Api.Sends.Select(s => s.Request.MessageSequence).ToArray());
        Assert.IsTrue(h.Api.Sends.All(s => s.Request.MessageId == source.Message.Id && s.Request.EventId is null));
    }

    [TestMethod]
    public async Task InteractionProgressUsesOuterEventContextAndNeverOldMenuMessageId()
    {
        var h = new Harness();
        var evt = Interaction("c2c", 2, messageId: "old-menu-message");
        await h.Handler.HandleAsync(evt);
        var callback = h.Core.Callbacks.Single();
        var progress = BotNotificationEvent.Progress(BotPlatform.QqOfficial, h.Options.BotInstanceId, callback.ChatId, "处理中", "command-progress:callback", null, DateTimeOffset.UtcNow)
            with { SourceEventId = callback.CallbackQueryId };
        await h.Sender.SendNotificationAsync(progress);
        var request = h.Api.Sends.Single().Request;
        Assert.AreEqual(evt.Id, request.EventId);
        Assert.IsNull(request.MessageId);
        Assert.AreEqual("interaction-id", h.Api.Acknowledgements.Single().Id);
        await h.Sender.SendNotificationAsync(progress with { MessageKey = "command-progress:invalid", SourceEventId = "interaction-id" });
        await h.Sender.SendNotificationAsync(progress with { MessageKey = "command-progress:missing", SourceEventId = null, SourceMessageId = "old-menu-message" });
        Assert.HasCount(1, h.Api.Sends);
    }

    [TestMethod]
    public async Task ProgressCannotBorrowSourceFromAnotherChatOrConsumeFinalTwoSlots()
    {
        var h = new Harness();
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/ping"), out var source));
        h.References.RememberIncoming(source);
        var progress = BotNotificationEvent.Progress(BotPlatform.QqOfficial, h.Options.BotInstanceId, source.ChatId, "处理中", "command-progress:fixture", null, DateTimeOffset.UtcNow)
            with { SourceMessageId = source.Message.Id };
        await h.Sender.SendNotificationAsync(progress with { ChatId = "qqbot:12345:user:other-user" });
        Assert.HasCount(0, h.Api.Sends);
        await h.Sender.SendResponseAsync(source, Response(("one", ""), ("two", "")));
        await h.Sender.SendNotificationAsync(progress);
        Assert.HasCount(2, h.Api.Sends);
        await h.Sender.SendResponseAsync(source, Response(("final one", ""), ("final two", "")));
        CollectionAssert.AreEqual(new int?[] { 1, 2, 3, 4 }, h.Api.Sends.Select(s => s.Request.MessageSequence).ToArray());
    }

    [TestMethod]
    public async Task LocalMediaRejectionBecomesVisibleTextBeforeAnyMediaPost()
    {
        var h = new Harness();
        using var http = new HttpClient(new NoNetworkHandler());
        using var sdk = new QQBotClient(http, new QQBotClientOptions { AppId = h.Options.AppId, AppSecret = "fixture" });
        var media = new QQOfficialMediaTransfer(sdk, http);
        var sender = new QQOfficialMessageSender(h.Api, h.Gateway, h.References, new(TimeProvider.System), h.Options,
            NullLogger<QQOfficialMessageSender>.Instance, media);
        Assert.IsTrue(h.Mapper.TryMap(Event("DIRECT_MESSAGE_CREATE", "/ping"), out var source));
        await sender.SendResponseAsync(source, new() { Qq = new() { Messages = { new QqMessage
        {
            Attachment = new QqAttachment { FileName = "out.gif", ContentType = "image/gif", Content = ByteString.CopyFromUtf8("fixture") }
        } } } });
        Assert.HasCount(1, h.Api.Sends);
        Assert.Contains("QQ 单聊或群聊", h.Api.Sends.Single().Request.Content!);
        Assert.AreEqual(QQOfficialTargetKind.DirectMessage, h.Api.Sends.Single().Kind);
    }

    [TestMethod]
    public async Task UnacceptedMediaRouteNeverFetchesAttachmentsAndOrdinaryAttachmentsRemainQuotable()
    {
        var h = new Harness();
        using var http = new HttpClient(new NoNetworkHandler());
        using var sdk = new QQBotClient(http, new QQBotClientOptions { AppId = h.Options.AppId, AppSecret = "fixture" });
        var media = new QQOfficialMediaTransfer(sdk, http);
        var gateway = new QQOfficialCommandGateway(h.Core, h.Options, h.References, media);
        await gateway.ReloadAsync();
        var attachments = new[] { new { filename = "image.png", content_type = "image/png", url = "file:///forbidden" } };
        await h.Handler.HandleAsync(Event("C2C_MESSAGE_CREATE", "", id: "media-message", attachments: attachments));
        Assert.IsTrue(h.Mapper.TryMap(Event("C2C_MESSAGE_CREATE", "/ping", referenceMessage: "media-message"), out var source));
        Assert.AreEqual("image.png", h.References.ResolveAttachments(source)!.Single().Filename);
        await gateway.ExecuteAsync(source);
        Assert.IsNull(h.Core.Commands.Single().ReplyMedia);
        Assert.IsTrue(h.Mapper.TryMap(Event("GROUP_AT_MESSAGE_CREATE", "/ping", referenceMessage: "media-message"), out var other));
        Assert.IsNull(h.References.ResolveAttachments(other));
    }

    [TestMethod]
    public async Task FailedProfileWriteDoesNotPoisonDedupAndChangedNamesAreRecorded()
    {
        var h = new Harness();
        h.Core.ProfileRecorded = false;
        await h.Handler.HandleAsync(Event("C2C_MESSAGE_CREATE", "one", id: "one"));
        await h.Handler.HandleAsync(Event("C2C_MESSAGE_CREATE", "two", id: "two"));
        Assert.HasCount(2, h.Core.Profiles);
        h.Core.ProfileRecorded = true;
        await h.Handler.HandleAsync(Event("C2C_MESSAGE_CREATE", "three", id: "three"));
        await h.Handler.HandleAsync(Event("C2C_MESSAGE_CREATE", "four", id: "four"));
        Assert.HasCount(3, h.Core.Profiles);
        await h.Handler.HandleAsync(Event("C2C_MESSAGE_CREATE", "five", id: "five", nickname: "new name"));
        Assert.HasCount(4, h.Core.Profiles);
        Assert.AreEqual("new name", h.Core.Profiles.Last().Nickname);
    }

    private static QqMessage NativeMessage()
    {
        var message = new QqMessage { Text = "正文", FallbackText = "编号菜单全文：1-12", MenuToken = "menu-token" };
        foreach (var labels in new[] { Enumerable.Range(1, 5).Select(i => i.ToString()), Enumerable.Range(6, 5).Select(i => i.ToString()), new[] { "刷新", "下一页" } })
            message.ButtonRows.Add(new ResponseButtonRow { Buttons = { labels.Select(label => new ResponseButton { Text = label, Payload = "payload-" + label }) } });
        return message;
    }

    private static QQBotEvent Interaction(string scene, int chatType, string id = "interaction-id", int type = 11, string app = "12345", string? messageId = null, string channel = "channel-id",
        string payload = "opaque:signed:payload", string member = "user-id", string group = "group-id")
        => QQBotEvent.Parse(JsonSerializer.Serialize(new
        {
            op = 0, t = "INTERACTION_CREATE", id = "INTERACTION_CREATE:" + id, d = new
            {
                id, type, application_id = app, scene, chat_type = chatType,
                user_openid = "user-id", group_openid = group, group_member_openid = member, guild_id = "guild-id", channel_id = channel,
                data = new { type, resolved = new { button_data = payload, user_id = "user-id", message_id = messageId } }
            }
        }));

    private static int? Status(IResult result) => ((IStatusCodeHttpResult)result).StatusCode;

    private static HttpRequest Request(QQBotEvent evt, string appId, bool validSignature = true)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(evt, QQBotJson.Options);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var request = new DefaultHttpContext().Request;
        request.Headers["X-Bot-Appid"] = appId;
        request.Headers["X-Signature-Timestamp"] = timestamp;
        request.Headers["X-Signature-Ed25519"] = validSignature ? new QQBotSignature("gateway-test-fixture").Sign(timestamp, body) : new string('0', 128);
        request.Body = new MemoryStream(body);
        return request;
    }

    private static QQBotEvent Event(string type, string text, string id = "source-message", string user = "user-id",
        string group = "group-id", bool bot = false, string? referenceMessage = null, object? scene = null,
        object? attachments = null, object? mentions = null, string nickname = "test user")
        => QQBotEvent.Parse(JsonSerializer.Serialize(new
        {
            op = 0, t = type, id = "event-id", d = new
            {
                id, content = text, author = new { id = user, user_openid = user, member_openid = user, username = nickname, bot },
                group_openid = group, guild_id = "guild-id", channel_id = "channel-id",
                message_reference = referenceMessage is null ? null : new { message_id = referenceMessage }, message_scene = scene, attachments, mentions
            }
        }));

    private static CommandResponse Response(params (string Text, string MenuToken)[] messages)
    {
        var response = new CommandResponse { Qq = new QqResponse() };
        foreach (var (text, menuToken) in messages) response.Qq.Messages.Add(new QqMessage { Text = text, MenuToken = menuToken });
        return response;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Harness
    {
        public QQOfficialGatewayOptions Options { get; } = new() { AppId = "12345", BotInstanceId = "qq-official-test" };
        public FakeCore Core { get; } = new();
        public FakeApi Api { get; } = new();
        public QQOfficialBotIdentity Identity { get; } = new();
        public QQOfficialReferenceCache References { get; }
        public QQOfficialCommandGateway Gateway { get; }
        public QQOfficialMessageMapper Mapper { get; }
        public QQOfficialMessageSender Sender { get; }
        public QQOfficialUpdateHandler Handler { get; }
        public Harness(TimeProvider? clock = null)
        {
            References = new(clock ?? TimeProvider.System);
            Gateway = new(Core, Options, References);
            Mapper = new(Options, Identity);
            Sender = new(Api, Gateway, References, new QQOfficialReplyBudget(TimeProvider.System), Options, NullLogger<QQOfficialMessageSender>.Instance);
            Acknowledger = new(Api, Options, TimeProvider.System, NullLogger<QQOfficialInteractionAcknowledger>.Instance);
            Handler = new(Mapper, Gateway, References, Sender, NullLogger<QQOfficialUpdateHandler>.Instance, Options, Acknowledger);
        }
        public QQOfficialInteractionAcknowledger Acknowledger { get; }
    }

    private sealed class FakeCore : IQQOfficialCommandRouterClient
    {
        public List<CommandRequest> Commands { get; } = [];
        public List<QqMenuSelectionRequest> Selections { get; } = [];
        public List<BindQqMenuRequest> Bindings { get; } = [];
        public bool BindSucceeds { get; set; } = true;
        public List<CallbackRequest> Callbacks { get; } = [];
        public CommandResponse CallbackResponse { get; set; } = new() { Qq = new QqResponse() };
        public Task? CallbackWait { get; set; }
        public List<UserProfileRequest> Profiles { get; } = [];
        public bool ProfileRecorded { get; set; } = true;
        public bool CommandCompleted { get; private set; }
        public bool CallbackAfterCommandCompleted { get; private set; }
        public GetRoutesRequest? LastRoutesRequest { get; private set; }
        public string RouteCommand { get; set; } = "ping";
        public TimeSpan CommandDelay { get; set; }
        public CommandResponse CommandResponse { get; set; } = new() { Qq = new QqResponse() };
        public bool SelectedAfterBinding { get; private set; }
        public Task<GetRoutesResponse> GetRoutesAsync(GetRoutesRequest request, CancellationToken cancellationToken = default)
        {
            LastRoutesRequest = request;
            var result = new GetRoutesResponse { Version = 1 };
            if (request.CurrentVersion == 1) return Task.FromResult(new GetRoutesResponse { Version = 1, NotModified = true });
            result.Routes.Add(new RouteDescriptor { Command = RouteCommand, Aliases = { "p" }, RequiredPrivilege = UserPrivilege.Owner, SupportPlatforms = 4, Enabled = true });
            result.Routes.Add(new RouteDescriptor { Command = "legacy", SupportPlatforms = 2, Enabled = true });
            return Task.FromResult(result);
        }
        public async Task<CommandResponse> ExecuteCommandAsync(CommandRequest request, CancellationToken cancellationToken = default)
        { Commands.Add(request); await Task.Delay(CommandDelay, cancellationToken); CommandCompleted = true; return CommandResponse; }
        public async Task<CommandResponse> ExecuteCallbackAsync(CallbackRequest request, CancellationToken cancellationToken = default)
        { Callbacks.Add(request); CallbackAfterCommandCompleted = CommandCompleted; if (CallbackWait is not null) await CallbackWait.WaitAsync(cancellationToken); return CallbackResponse; }
        public Task<CommandResponse> ExecuteMenuSelectionAsync(QqMenuSelectionRequest request, CancellationToken cancellationToken = default)
        { Selections.Add(request); SelectedAfterBinding = Bindings.Count > 0; return Task.FromResult(new CommandResponse { Qq = new QqResponse() }); }
        public Task<BindQqMenuResponse> BindMenuAsync(BindQqMenuRequest request, CancellationToken cancellationToken = default)
        { Bindings.Add(request); return Task.FromResult(new BindQqMenuResponse { Bound = BindSucceeds }); }
        public Task<UserProfileResponse> RecordUserProfileAsync(UserProfileRequest request, CancellationToken cancellationToken = default)
        { Profiles.Add(request); return Task.FromResult(new UserProfileResponse { Recorded = ProfileRecorded }); }
    }

    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Unexpected network request.");
    }

    private sealed class FakeApi : IQQBotClient
    {
        public List<(QQOfficialTargetKind Kind, string Target, QQBotMessageRequest Request)> Sends { get; } = [];
        public Exception? SendException { get; set; }
        public int? FailSendNumber { get; set; }
        public List<(QQOfficialTargetKind Kind, string Target, string MessageId, int Sends)> Recalls { get; } = [];
        public Exception? RecallException { get; set; }
        public TimeSpan SendDelay { get; set; }
        public List<(string Id, int Code)> Acknowledgements { get; } = [];
        public Exception? AcknowledgementException { get; set; }
        private async Task<QQBotMessage> Send(QQOfficialTargetKind kind, string id, QQBotMessageRequest request)
        {
            int number;
            lock (Sends) { Sends.Add((kind, id, request)); number = Sends.Count; }
            await Task.Delay(SendDelay);
            if (SendException is { } error && (FailSendNumber is null || FailSendNumber == number)) throw error;
            return new QQBotMessage { Id = "sent-" + number, ExtInfo = new() { RefIdx = "ref-" + number } };
        }
        public Task<QQBotUser> GetMeAsync(CancellationToken cancellationToken = default) => Task.FromResult(new QQBotUser { Id = "bot" });
        public Task<QQBotGatewayInfo> GetGatewayAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<QQBotMessage> SendC2CMessageAsync(string id, QQBotMessageRequest request, CancellationToken cancellationToken = default) => Send(QQOfficialTargetKind.User, id, request);
        public Task<QQBotMessage> SendGroupMessageAsync(string id, QQBotMessageRequest request, CancellationToken cancellationToken = default) => Send(QQOfficialTargetKind.Group, id, request);
        public Task<QQBotMessage> SendChannelMessageAsync(string id, QQBotMessageRequest request, CancellationToken cancellationToken = default) => Send(QQOfficialTargetKind.Channel, id, request);
        public Task<QQBotMessage> SendDirectMessageAsync(string id, QQBotMessageRequest request, CancellationToken cancellationToken = default) => Send(QQOfficialTargetKind.DirectMessage, id, request);
        private Task Recall(QQOfficialTargetKind kind, string id, string messageId)
        {
            lock (Recalls) Recalls.Add((kind, id, messageId, Sends.Count));
            return RecallException is { } error ? Task.FromException(error) : Task.CompletedTask;
        }
        public Task DeleteC2CMessageAsync(string id, string messageId, CancellationToken cancellationToken = default)
            => Recall(QQOfficialTargetKind.User, id, messageId);
        public Task DeleteGroupMessageAsync(string id, string messageId, CancellationToken cancellationToken = default)
            => Recall(QQOfficialTargetKind.Group, id, messageId);
        public Task DeleteChannelMessageAsync(string id, string messageId, bool hideTip = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteDirectMessageAsync(string id, string messageId, bool hideTip = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<QQBotMediaUpload> UploadC2CMediaAsync(string id, QQBotMediaUploadRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<QQBotMediaUpload> UploadGroupMediaAsync(string id, QQBotMediaUploadRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<QQBotDirectMessageSession> CreateDirectMessageAsync(string recipientId, string sourceGuildId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AcknowledgeInteractionAsync(string interactionId, int code = 0, CancellationToken cancellationToken = default)
        {
            lock (Acknowledgements) Acknowledgements.Add((interactionId, code));
            return AcknowledgementException is { } error ? Task.FromException(error) : Task.CompletedTask;
        }
        public Task<T> SendAsync<T>(HttpMethod method, string relativePath, object? body = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
