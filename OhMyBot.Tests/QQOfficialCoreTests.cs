using System.Text.Json;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OhMyBot.Contracts.Events;
using OhMyBot.Contracts.Grpc;
using OhMyBot.Core.Commanding.Callbacks;
using OhMyBot.Core.Commanding.Commands;
using OhMyBot.Core.Commanding.Presentation;
using OhMyBot.Core.Commanding.Qq;
using OhMyBot.Core.Infrastructure.Data;
using OhMyBot.Core.Infrastructure.Identity;
using OhMyBot.Core.Infrastructure.Messaging;
using OhMyBot.Core.Infrastructure.ScheduledTasks;

namespace OhMyBot.Tests;

[TestClass]
public sealed class QQOfficialCoreTests
{
    private const string OwnerUid = "qqbot:100:user:owner";

    [TestMethod]
    public async Task NativeConversionSplitsLargeKeyboardAndKeepsEachBlockNumberedIndexAndAttachment()
    {
        await using var h = new Harness();
        var response = CommandResponses.TelegramPlain(Identity(), "任务列表");
        for (var row = 0; row < 6; row++)
            response.AddButtonRow(new ResponseButtonRow
            {
                Buttons = { Enumerable.Range(1, 6).Select(column => new ResponseButton
                    { Text = $"{row * 6 + column}", Payload = $"opaque-{row * 6 + column}" }) }
            });
        response.Telegram.Messages[0].Document = new TelegramDocument
            { FileName = "image.png", ContentType = "image/png", Content = ByteString.CopyFrom(new byte[] { 1, 2 }) };
        var expected = response.Clone();
        var converted = await h.RenderAsync(response);
        Assert.AreEqual(3, converted.Qq.Messages.Count);
        Assert.AreEqual("任务列表", converted.Qq.Messages[0].Text);
        Assert.AreEqual("更多选项（2/3）", converted.Qq.Messages[1].Text);
        Assert.AreEqual("更多选项（3/3）", converted.Qq.Messages[2].Text);
        Assert.AreEqual(1, converted.Qq.Messages.Count(message => message.Attachment is not null));
        Assert.AreEqual("image.png", converted.Qq.Messages[0].Attachment.FileName);
        CollectionAssert.AreEqual(expected.Telegram.Messages[0].ButtonRows.SelectMany(row => row.Buttons).Select(button => button.Payload).ToArray(),
            Buttons(converted).Select(button => button.Payload).ToArray());
        for (var block = 0; block < converted.Qq.Messages.Count; block++)
        {
            var message = converted.Qq.Messages[block];
            Assert.IsTrue(message.ButtonRows.Count <= 5 && message.ButtonRows.All(row => row.Buttons.Count <= 5));
            var choices = message.ButtonRows.SelectMany(row => row.Buttons).ToArray();
            Assert.IsTrue(await h.MenuStore.BindAsync("chat", $"sent-{block}", OwnerUid, BotChatType.Private, message.MenuToken,
                platform: BotPlatform.QqOfficial, botInstanceId: "bot"));
            for (var choice = 0; choice < choices.Length; choice++)
            {
                StringAssert.Contains(message.FallbackText, $"{choice + 1}. {choices[choice].Text}");
                Assert.AreEqual(choices[choice].Payload, await h.MenuStore.ResolveAsync("chat", $"sent-{block}", OwnerUid, BotChatType.Private, choice,
                    platform: BotPlatform.QqOfficial, botInstanceId: "bot"));
            }
        }

        var wire = CommandResponse.Parser.ParseFrom(converted.ToByteArray());
        Assert.AreEqual(converted, wire);
        expected.Telegram.Messages[0].ButtonRows[0].Buttons[0].Text = "changed";
        Assert.AreEqual("1", converted.Qq.Messages[0].ButtonRows[0].Buttons[0].Text);
    }

    [TestMethod]
    public async Task ConversionPreservesPlainStackTextAndBothAttachmentKinds()
    {
        await using var h = new Harness();
        const string literal = "at Type`1.Method() in C:\\code\\source.cs\n`literal`";
        var plain = await h.RenderAsync(CommandResponses.TelegramPlain(Identity(), literal));
        Assert.AreEqual(literal, plain.Qq.Messages.Single().Text);
        var markdown = await h.RenderAsync(CommandResponses.TelegramMarkdown(Identity(),
            MarkdownV2.Escape("[a] .\\path") + " " + MarkdownV2.CodeSpan("code")));
        Assert.AreEqual("[a] .\\path code", markdown.Qq.Messages.Single().Text);

        var document = await h.RenderAsync(CommandResponses.TelegramDocument(Identity(), "image.png", "image/png", new byte[] { 1, 2, 3 }, "图片"));
        var message = document.Qq.Messages.Single();
        Assert.AreEqual("图片", message.Text);
        Assert.AreEqual("image.png", message.Attachment.FileName);
        Assert.AreEqual("image/png", message.Attachment.ContentType);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, message.Attachment.Content.ToByteArray());
        Assert.IsFalse(message.Attachment.IsSticker);
        var sticker = await h.RenderAsync(CommandResponses.TelegramSticker(Identity(), "sticker.webp", "image/webp", new byte[] { 4, 5 }));
        Assert.IsTrue(sticker.Qq.Messages.Single().Attachment.IsSticker);
        Assert.AreEqual(sticker, CommandResponse.Parser.ParseFrom(sticker.ToByteArray()));
    }

    [TestMethod]
    public async Task OfficialAndOneBotRenderDifferentViewsWithoutChangingCallbackMeaning()
    {
        await using var h = new Harness();
        var source = CommandResponses.TelegramPlain(Identity(), "面板");
        source.AddButtonRow(new ResponseButtonRow { Buttons = { new ResponseButton { Text = "确认", Payload = "opaque" } } });
        source.CallbackAnswerText = "请先选择一个项目";
        var official = await h.RenderAsync(source.Clone());
        var legacy = await h.Converter.ToQqAsync(source.Clone(), BotChatType.Private);
        StringAssert.Contains(official.Qq.Messages[0].Text, "请先选择一个项目\n\n面板");
        Assert.DoesNotContain("1. 确认", official.Qq.Messages[0].Text);
        StringAssert.Contains(official.Qq.Messages[0].FallbackText, "1. 确认");
        Assert.AreEqual("opaque", official.Qq.Messages[0].ButtonRows[0].Buttons[0].Payload);
        Assert.AreEqual(0, legacy.Qq.Messages[0].ButtonRows.Count);
        StringAssert.Contains(legacy.Qq.Messages[0].Text, "1. 确认");
    }

    [TestMethod]
    public async Task AddingButtonsKeepsAllMessagesAndExistingAttachment()
    {
        await using var h = new Harness();
        var source = CommandResponses.Qq(Identity(), "one", "two");
        source.Qq.Messages[1].Attachment = new QqAttachment
            { FileName = "sticker.webp", ContentType = "image/webp", Content = ByteString.CopyFrom(new byte[] { 7, 8 }), IsSticker = true };
        source.AddButtonRow(new ResponseButtonRow { Buttons = { new ResponseButton { Text = "next", Payload = "opaque" } } });
        var converted = await h.RenderAsync(source);
        CollectionAssert.AreEqual(new[] { "one", "two" }, converted.Qq.Messages.Select(message => message.Text).ToArray());
        Assert.AreEqual("opaque", converted.Qq.Messages[0].ButtonRows[0].Buttons[0].Payload);
        Assert.IsTrue(converted.Qq.Messages[1].Attachment.IsSticker);
        CollectionAssert.AreEqual(new byte[] { 7, 8 }, converted.Qq.Messages[1].Attachment.Content.ToByteArray());
    }

    [TestMethod]
    public async Task TaskPagesKeepTwoFiveColumnRowsAndHideUnavailableNavigation()
    {
        await using var h = new Harness();
        h.Registry.RegisterPlugin("alpha", Enumerable.Range(1, 12).Select(i => new TestTask($"alpha:task-{i:00}", _ => Task.CompletedTask)));
        h.Registry.RegisterPlugin("beta", Enumerable.Range(1, 9).Select(i => new TestTask($"beta:task-{i:00}", _ => Task.CompletedTask)));
        var first = await h.ListAsync();
        CollectionAssert.AreEqual(new[] { "1", "2", "3", "4", "5" }, Row(first, 0));
        CollectionAssert.AreEqual(new[] { "6", "7", "8", "9", "10" }, Row(first, 1));
        CollectionAssert.AreEqual(new[] { "刷新", "下一页" }, Row(first, 2));
        StringAssert.Contains(first.QqText(), "[alpha]\n1. task-01");
        Assert.DoesNotContain("alpha:", first.QqText());
        var second = await h.ClickAsync(first, "下一页");
        CollectionAssert.AreEqual(new[] { "上一页", "刷新", "下一页" }, Row(second, 2));
        StringAssert.Contains(second.QqText(), "[beta]\n13. task-01");
        var detail = await h.ClickAsync(second, "13");
        StringAssert.Contains(detail.QqText(), "名称：beta:task-01");
        StringAssert.Contains(detail.QqText(), "所属插件：beta");
        var returned = await h.ClickAsync(detail, "返回列表");
        var last = await h.ClickAsync(returned, "下一页");
        CollectionAssert.AreEqual(new[] { "21" }, Row(last, 0));
        CollectionAssert.AreEqual(new[] { "上一页", "刷新" }, Row(last, 1));
        StringAssert.Contains((await h.ClickAsync(last, "刷新")).QqText(), "第 3/3 页");
    }

    [TestMethod]
    public async Task EmptyAndSingleTaskPagesKeepOnlyAvailableButtons()
    {
        await using var h = new Harness();
        CollectionAssert.AreEqual(new[] { "刷新" }, Buttons(await h.ListAsync()).Select(button => button.Text).ToArray());
        h.Registry.RegisterPlugin("plugin", [new TestTask("plugin:only", _ => Task.CompletedTask)]);
        CollectionAssert.AreEqual(new[] { "1", "刷新" }, Buttons(await h.ListAsync()).Select(button => button.Text).ToArray());
    }

    [TestMethod]
    public async Task NativeTaskButtonsExecuteCancelAndToggleWithoutLosingState()
    {
        await using var h = new Harness();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = new TestTask("plugin:run", async token => { started.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); });
        h.Registry.RegisterPlugin("plugin", [task]);
        var detail = await h.ClickAsync(await h.ListAsync(), "1");
        CollectionAssert.AreEqual(new[] { "执行一次", "禁用调度" }, Row(detail, 0));
        var running = await h.ClickAsync(detail, "执行一次");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var disabled = await h.ClickAsync(running, "禁用调度");
        Assert.IsFalse(task.Enabled);
        Assert.IsTrue(task.IsRunning);
        var cancelling = await h.ClickAsync(disabled, "取消本次执行");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (task.IsRunning) await Task.Delay(5, timeout.Token);
        Assert.AreEqual(ManagedTaskOutcome.Canceled, task.Status.Outcome);
        var enabled = await h.ClickAsync(cancelling, "启用调度");
        Assert.IsTrue(task.Enabled);
        StringAssert.Contains(enabled.QqText(), "最后开始：");
        StringAssert.Contains(enabled.QqText(), "最后结束：");
    }

    [TestMethod]
    public async Task NativeTaskErrorsKeepStackTraceAndPagingAndRedactSecrets()
    {
        await using var h = new Harness();
        var task = new TestTask("plugin:failure", _ => throw new InvalidOperationException("password=secret\n" + new string('x', 6000)));
        h.Registry.RegisterPlugin("plugin", [task]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => task.ExecuteAsync());
        var detail = await h.ClickAsync(await h.ListAsync(), "1");
        var error = await h.ClickAsync(detail, "查看报错详情");
        StringAssert.Contains(error.QqText(), nameof(InvalidOperationException));
        Assert.DoesNotContain("password=secret", error.QqText());
        Assert.IsFalse(Buttons(error).Any(button => button.Text == "上一页"));
        var all = new List<string> { error.QqText() };
        while (Buttons(error).Any(button => button.Text == "下一页"))
        {
            error = await h.ClickAsync(error, "下一页");
            all.Add(error.QqText());
        }
        Assert.IsTrue(Buttons(error).Any(button => button.Text == "上一页"));
        Assert.Contains("ExecuteCoreAsync", string.Join('\n', all));
        StringAssert.Contains((await h.ClickAsync(error, "返回任务详情")).QqText(), "本次/最近执行报错数：1");
    }

    [TestMethod]
    public async Task NativeCallbackRechecksChatSenderOwnerAndTaskRegistration()
    {
        await using var h = new Harness();
        var task = new TestTask("plugin:task", _ => Task.CompletedTask);
        h.Registry.RegisterPlugin("plugin", [task]);
        var detail = await h.ClickAsync(await h.ListAsync(), "1");
        var payload = Buttons(detail).Single(button => button.Text == "执行一次").Payload;
        Assert.AreEqual(1, (await h.ClickPayloadAsync(payload, chat: "different")).Code);
        Assert.AreEqual(1, (await h.ClickPayloadAsync(payload, user: "qqbot:100:user:other")).Code);
        Assert.IsNull(task.LastStartedAt);
        h.Identity.Privilege = UserPrivilege.Admin;
        Assert.AreEqual("TaskManagementForbidden", (await h.ClickPayloadAsync(payload)).ErrorCode);
        Assert.IsNull(task.LastStartedAt);
        h.Identity.Privilege = UserPrivilege.Owner;
        var reloaded = await h.ClickAsync(await h.ListAsync(), "1");
        h.Registry.UnregisterPlugin("plugin");
        var replacement = new TestTask("plugin:task", _ => Task.CompletedTask);
        h.Registry.RegisterPlugin("plugin", [replacement]);
        StringAssert.Contains((await h.ClickAsync(reloaded, "执行一次")).QqText(), "重新加载");
        Assert.IsNull(replacement.LastStartedAt);
    }

    [TestMethod]
    public async Task InteractiveNotificationRoundTripsPerMessageKeyboardAndLegacyPublisherStillWorks()
    {
        IReadOnlyList<BotNotificationKeyboard?> keyboards = [
            new([new([new("1", "a"), new("2", "b")]), new([new("刷新", "refresh")])]),
            null,
            new([new([new("返回", "back")])])];
        var notification = BotNotificationEvent.Create(BotPlatform.QqOfficial, "bot", "chat", ["one", "two", "three"],
            DateTimeOffset.UtcNow, ["menu", "", "back-menu"], keyboards, ["1. one", "two", "1. back"]);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var parsed = JsonSerializer.Deserialize<BotNotificationEvent>(JsonSerializer.Serialize(notification, options), options)!;
        Assert.AreEqual(BotNotificationEvent.QqOfficialEventType, parsed.Type);
        Assert.AreEqual("b", parsed.Keyboards![0]!.Rows[0].Buttons[1].Payload);
        Assert.AreEqual("刷新", parsed.Keyboards[0]!.Rows[1].Buttons[0].Text);
        Assert.IsNull(parsed.Keyboards[1]);
        Assert.AreEqual("back", parsed.Keyboards[2]!.Rows[0].Buttons[0].Payload);
        CollectionAssert.AreEqual(notification.FallbackMessages!.ToArray(), parsed.FallbackMessages!.ToArray());

        var legacy = new LegacyPublisher();
        await ((INotificationPublisher)legacy).PublishInteractiveAsync(BotPlatform.QqOfficial, "bot", "chat", notification.Messages,
            keyboards, notification.MenuTokens, notification.FallbackMessages);
        CollectionAssert.AreEqual(notification.FallbackMessages!.ToArray(), legacy.Messages!.ToArray());
        var oldJson = JsonSerializer.Serialize(BotNotificationEvent.Telegram("bot", "chat", ["legacy"], DateTimeOffset.UtcNow), options);
        Assert.IsNull(JsonSerializer.Deserialize<BotNotificationEvent>(oldJson, options)!.Keyboards);
    }

    [TestMethod]
    public async Task LargeInteractiveNotificationSplitsWithoutMixingOtherMessagesOrIndexes()
    {
        await using var h = new Harness();
        var keyboard = new BotNotificationKeyboard(Enumerable.Range(0, 6).Select(row =>
            new BotNotificationButtonRow(Enumerable.Range(1, 6).Select(column =>
                new BotNotificationButton($"{row * 6 + column}", $"payload-{row * 6 + column}")).ToArray())).ToArray());
        var source = BotNotificationEvent.Create(BotPlatform.QqOfficial, "bot", "chat", ["before", "panel", "after"], DateTimeOffset.UtcNow,
            ["before-token", "old-large-token", ""], [null, keyboard, null], ["before-fallback", "old-fallback", "after"]);
        var rendered = await h.Converter.ToOfficialNotificationAsync(source);
        CollectionAssert.AreEqual(new[] { "before", "panel", "更多选项（2/3）", "更多选项（3/3）", "after" }, rendered.Messages.ToArray());
        Assert.AreEqual("before-token", rendered.MenuTokens![0]);
        Assert.IsNull(rendered.Keyboards![0]);
        Assert.IsNull(rendered.Keyboards[4]);
        CollectionAssert.AreEqual(Enumerable.Range(1, 36).Select(i => $"payload-{i}").ToArray(),
            rendered.Keyboards.Where(value => value is not null).SelectMany(value => value!.Rows).SelectMany(row => row.Buttons).Select(button => button.Payload).ToArray());
        for (var block = 1; block <= 3; block++)
        {
            var current = rendered.Keyboards[block]!;
            Assert.IsTrue(current.Rows.Count <= 5 && current.Rows.All(row => row.Buttons.Count <= 5));
            var buttons = current.Rows.SelectMany(row => row.Buttons).ToArray();
            Assert.IsTrue(await h.MenuStore.BindAsync("chat", $"notification-{block}", OwnerUid, BotChatType.Private, rendered.MenuTokens[block],
                platform: BotPlatform.QqOfficial, botInstanceId: "bot"));
            Assert.AreEqual(buttons[^1].Payload, await h.MenuStore.ResolveAsync("chat", $"notification-{block}", OwnerUid, BotChatType.Private, buttons.Length - 1,
                platform: BotPlatform.QqOfficial, botInstanceId: "bot"));
        }
    }

    [TestMethod]
    public async Task CallbackProgressUsesInteractionEventAndNumberedSelectionUsesUserMessage()
    {
        await using var h = new Harness();
        var payload = await h.CallbackStore.PutAsync("progress", 1, "chat", OwnerUid, new { });
        await h.ClickPayloadAsync(payload, queryId: "interaction-event", messageId: "old-bot-menu");
        Assert.AreEqual("interaction-event", h.Progress.Events.Single().SourceEventId);
        Assert.IsNull(h.Progress.Events.Single().SourceMessageId);
        payload = await h.CallbackStore.PutAsync("progress", 1, "chat", OwnerUid, new { });
        await h.ClickPayloadAsync(payload, messageId: "user-selection");
        Assert.AreEqual("user-selection", h.Progress.Events.Last().SourceMessageId);
        Assert.IsNull(h.Progress.Events.Last().SourceEventId);
        Assert.Throws<ArgumentException>(() => BotNotificationEvent.Progress(BotPlatform.QqOfficial, "bot", "chat", "progress", "key", null,
            DateTimeOffset.UtcNow, "source", "event"));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var parsed = JsonSerializer.Deserialize<BotNotificationEvent>(JsonSerializer.Serialize(h.Progress.Events[0], options), options)!;
        Assert.AreEqual("interaction-event", parsed.SourceEventId);
        Assert.IsNull(parsed.SourceMessageId);
    }

    private static ResolvedIdentity Identity() => new(1, UserPrivilege.Owner, BotPlatform.QqOfficial, OwnerUid);
    private static IEnumerable<ResponseButton> Buttons(CommandResponse response) => response.Qq.Messages.SelectMany(message => message.ButtonRows).SelectMany(row => row.Buttons);
    private static string[] Row(CommandResponse response, int row) => response.Qq.Messages[0].ButtonRows[row].Buttons.Select(button => button.Text).ToArray();

    private sealed class LegacyPublisher : INotificationPublisher
    {
        public IReadOnlyList<string>? Messages { get; private set; }
        public Task PublishAsync(BotPlatform platform, string botInstanceId, string chatId, IReadOnlyList<string> messages,
            IReadOnlyList<string>? menuTokens = null, CancellationToken cancellationToken = default)
        { Messages = messages; return Task.CompletedTask; }
        public Task PublishTelegramAsync(string botInstanceId, string chatId, IReadOnlyList<string> messages, CancellationToken cancellationToken = default)
            => PublishAsync(BotPlatform.Telegram, botInstanceId, chatId, messages, cancellationToken: cancellationToken);
    }

    private sealed class ProgressPublisher : ICommandProgressPublisher
    {
        public List<BotNotificationEvent> Events { get; } = [];
        public Task PublishProgressAsync(BotPlatform platform, string botInstanceId, string chatId, string message, string messageKey,
            string? editMessageId = null, CancellationToken cancellationToken = default)
            => PublishProgressWithSourceAsync(platform, botInstanceId, chatId, message, messageKey, editMessageId, cancellationToken: cancellationToken);
        public Task PublishProgressWithSourceAsync(BotPlatform platform, string botInstanceId, string chatId, string message, string messageKey,
            string? editMessageId = null, string? sourceMessageId = null, string? sourceEventId = null, CancellationToken cancellationToken = default)
        {
            Events.Add(BotNotificationEvent.Progress(platform, botInstanceId, chatId, message, messageKey, editMessageId, DateTimeOffset.UtcNow, sourceMessageId, sourceEventId));
            return Task.CompletedTask;
        }
    }

    private sealed class ProgressHandler : IPluginCallbackHandler
    {
        public IReadOnlyCollection<string> ActionTypes { get; } = ["progress"];
        public async Task<CommandResponse> ExecuteAsync(string actionType, CommandContext context, CallbackAction action, string editMessageId,
            CancellationToken cancellationToken = default)
        {
            await context.Progress!.ReportAsync("processing", cancellationToken);
            return CommandResponses.Text("done", context);
        }
    }

    private sealed class TestTask(string name, Func<CancellationToken, Task> run) : ManagedTaskBase(true, "10 0 * * *", TimeProvider.System)
    {
        public override string Name => name;
        public override string Description => "Test task";
        protected override Task ExecuteCoreAsync(CancellationToken cancellationToken) => run(cancellationToken);
    }

    private sealed class MutableIdentityCache : IIdentityCache
    {
        public UserPrivilege Privilege { get; set; } = UserPrivilege.Owner;
        public Task<CachedIdentity?> GetAsync(BotPlatform platform, string userId, CancellationToken cancellationToken = default)
            => Task.FromResult<CachedIdentity?>(new CachedIdentity(userId == OwnerUid ? 1 : 2, Privilege));
        public Task SetAsync(BotPlatform platform, string userId, CachedIdentity identity, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveAsync(BotPlatform platform, string userId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly CoreDbContext _db;
        private readonly TaskCommandDslProvider _provider;
        private readonly CallbackExecutionService _callbacks;
        public MutableIdentityCache Identity { get; } = new();
        public ManagedTaskRegistry Registry { get; } = new([]);
        public QqMenuStore MenuStore { get; }
        public QqMenuConverter Converter { get; }
        public CallbackActionStore CallbackStore { get; }
        public ProgressPublisher Progress { get; } = new();

        public Harness()
        {
            _services = new ServiceCollection().AddDistributedMemoryCache().BuildServiceProvider();
            var cache = _services.GetRequiredService<IDistributedCache>();
            var store = new CallbackActionStore(cache, Options.Create(new CallbackActionOptions()));
            CallbackStore = store;
            MenuStore = new QqMenuStore(cache, Options.Create(new QqMenuOptions()));
            Converter = new QqMenuConverter(MenuStore);
            _provider = new TaskCommandDslProvider(Registry, new ManagedTaskControlService(Registry, NullLogger<ManagedTaskControlService>.Instance), store, TimeProvider.System);
            _db = new CoreDbContext(new DbContextOptionsBuilder<CoreDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            var plugins = new PluginCallbackRegistry();
            plugins.RegisterPlugin("test", [new ProgressHandler()]);
            _callbacks = new CallbackExecutionService(new CoreIdentityService(_db, Identity, TimeProvider.System), store,
                _services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, pluginCallbacks: plugins,
                progressPublisher: Progress, taskProvider: _provider);
        }

        public Task<CommandResponse> RenderAsync(CommandResponse response) => Converter.ToOfficialQqAsync(response, BotChatType.Private);
        public async Task<CommandResponse> ListAsync()
            => await RenderAsync(await _provider.BuildListAsync(new CommandContext(new CommandRequest
                { Platform = BotPlatform.QqOfficial, UserId = OwnerUid, ChatId = "chat", ChatType = BotChatType.Private, MessageId = "message", BotInstanceId = "bot" },
                QQOfficialCoreTests.Identity(), TimeProvider.System.GetTimestamp(), CancellationToken.None)));
        public Task<CommandResponse> ClickAsync(CommandResponse response, string label)
            => ClickPayloadAsync(Buttons(response).Single(button => button.Text == label).Payload);
        public async Task<CommandResponse> ClickPayloadAsync(string payload, string chat = "chat", string user = OwnerUid, string? queryId = null,
            string messageId = "panel-message")
            => await RenderAsync(await _callbacks.ExecuteAsync(new CallbackRequest
                { Platform = BotPlatform.QqOfficial, UserId = user, ChatId = chat, ChatType = BotChatType.Private, BotInstanceId = "bot", MessageId = messageId,
                    CallbackQueryId = queryId ?? string.Empty, Payload = payload }));
        public async ValueTask DisposeAsync() { await _db.DisposeAsync(); await _services.DisposeAsync(); }
    }
}
