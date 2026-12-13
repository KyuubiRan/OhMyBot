using Grpc.Core;
using OhMyBot.Contracts.Grpc;
using OhMyBot.Core.Commanding.Admin;
using OhMyBot.Core.Commanding.Callbacks;
using OhMyBot.Core.Commanding.Commands;
using OhMyBot.Core.Commanding.Platform;
using OhMyBot.Core.Commanding.Qq;
using OhMyBot.Core.Infrastructure.Terminal;
using OhMyBot.Core.Infrastructure.UserProfiles;

namespace OhMyBot.Core.Infrastructure.Grpc;

public sealed class CommandRouterGrpcService(
    CommandExecutionService commandExecutionService,
    CallbackExecutionService callbackExecutionService,
    PlatformUserProfileService userProfileService,
    QqMenuStore qqMenuStore,
    QqMenuConverter qqMenuConverter,
    PlatformRequestDispatcher platformRequestDispatcher,
    IServiceScopeFactory scopeFactory,
    InteractiveConsoleOutputQueue consoleOutputQueue,
    ILogger<CommandRouterGrpcService> logger) : CommandRouter.CommandRouterBase
{
    private const int DefaultRemoteHistoryCount = 100;
    private const int MaxRemoteHistoryPageSize = 1000;

    public override async Task<CommandResponse> ExecuteCommand(CommandRequest request, ServerCallContext context)
    {
        var response = await commandExecutionService.ExecuteAsync(request, context.CancellationToken);
        return await RenderAsync(response, request.Platform, request.ChatType, context.CancellationToken);
    }

    public override Task<GetRoutesResponse> GetRoutes(GetRoutesRequest request, ServerCallContext context)
    {
        return commandExecutionService.GetRoutesAsync(request, context.CancellationToken);
    }

    public override async Task<CommandResponse> ExecuteCallback(CallbackRequest request, ServerCallContext context)
    {
        var response = await callbackExecutionService.ExecuteAsync(request, context.CancellationToken);
        return await RenderAsync(response, request.Platform, request.ChatType, context.CancellationToken);
    }

    public override async Task<BindQqMenuResponse> BindQqMenu(BindQqMenuRequest request, ServerCallContext context)
    {
        var bound = await qqMenuStore.BindAsync(
            request.ChatId,
            request.MessageId,
            request.SenderId,
            request.ChatType,
            request.MenuToken,
            context.CancellationToken,
            platform: request.Platform == BotPlatform.Unspecified ? BotPlatform.Qq : request.Platform,
            botInstanceId: request.BotInstanceId);
        return new BindQqMenuResponse { Bound = bound };
    }

    public override async Task<CommandResponse> ExecuteQqMenuSelection(QqMenuSelectionRequest request, ServerCallContext context)
    {
        var platform = request.Platform == BotPlatform.Unspecified ? BotPlatform.Qq : request.Platform;
        if (platform is not (BotPlatform.Qq or BotPlatform.QqOfficial)) return SilentQq();
        // 解析序号（1-based）。非数字/越界 → 静默，避免误触发或刷屏。
        if (!int.TryParse(request.Selection.Trim(), out var choice) || choice < 1)
        {
            return SilentQq();
        }

        var replyTo = string.IsNullOrEmpty(request.ReplyToMessageId) ? null : request.ReplyToMessageId;
        var payload = await qqMenuStore.ResolveAsync(
            request.ChatId,
            replyTo,
            request.UserId,
            request.ChatType,
            choice - 1,
            context.CancellationToken,
            platform: platform,
            botInstanceId: request.BotInstanceId);
        if (payload is null)
        {
            // 菜单已过期 / 选项越界 / 非菜单回复：静默忽略。
            return SilentQq();
        }

        var response = await callbackExecutionService.ExecuteAsync(new CallbackRequest
        {
            Platform = platform,
            BotInstanceId = request.BotInstanceId,
            ChatId = request.ChatId,
            UserId = request.UserId,
            MessageId = request.MessageId,
            ChatType = request.ChatType,
            Payload = payload
        }, context.CancellationToken);

        return await RenderAsync(response, platform, request.ChatType, context.CancellationToken);
    }

    private Task<CommandResponse> RenderAsync(CommandResponse response, BotPlatform platform, BotChatType chatType, CancellationToken cancellationToken)
        => platform switch
        {
            BotPlatform.QqOfficial => qqMenuConverter.ToOfficialQqAsync(response, chatType, cancellationToken),
            BotPlatform.Qq => qqMenuConverter.ToQqAsync(response, chatType, cancellationToken),
            _ => Task.FromResult(response)
        };

    private static CommandResponse SilentQq() => new() { Qq = new QqResponse() };

    public override async Task<PlatformRequestAck> ReportPlatformRequest(
        PlatformRequestReport request,
        ServerCallContext context)
    {
        var notice = new PlatformRequestNotice(
            request.Platform,
            request.BotInstanceId,
            request.Kind,
            request.Flag,
            request.RequesterId,
            request.RequesterName,
            request.GroupId,
            request.Comment,
            DateTimeOffset.FromUnixTimeSeconds(request.OccurredAt),
            request.RequesterProfile.Count == 0 ? null : new Dictionary<string, string>(request.RequesterProfile));
        var accepted = await platformRequestDispatcher.DispatchAsync(notice, context.CancellationToken);
        if (!accepted)
        {
            logger.LogDebug(
                "无插件监听平台待审批请求，已忽略。platform={Platform} kind={Kind} requester={Requester}",
                request.Platform,
                request.Kind,
                request.RequesterId);
        }

        return new PlatformRequestAck { Accepted = accepted };
    }

    public override async Task<UserProfileResponse> RecordUserProfile(UserProfileRequest request, ServerCallContext context)
    {
        await userProfileService.RecordAsync(request, context.CancellationToken);
        return new UserProfileResponse { Recorded = true };
    }

    public override async Task OpenAdminConsole(
        IAsyncStreamReader<AdminConsoleInput> requestStream,
        IServerStreamWriter<AdminConsoleOutput> responseStream,
        ServerCallContext context)
    {
        using var stopLogs = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        var writeGate = new SemaphoreSlim(1, 1);
        await using var logSubscription = consoleOutputQueue.Subscribe(DefaultRemoteHistoryCount);

        async Task WriteAsync(AdminConsoleOutput output, CancellationToken cancellationToken)
        {
            await writeGate.WaitAsync(cancellationToken);
            try
            {
                await responseStream.WriteAsync(output, cancellationToken);
            }
            finally
            {
                writeGate.Release();
            }
        }

        foreach (var item in logSubscription.InitialHistory)
        {
            await WriteAsync(ToOutput(item.Segments), context.CancellationToken);
        }

        await WriteAsync(ToOutput([new ConsoleTextSegment(
            $"Connected to OhMyBot Core. Replayed {logSubscription.InitialHistory.Count} latest log entries. " +
            "Type 'history [count]' to load older entries or 'exit' to leave remote console.")]), context.CancellationToken);

        var logTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var item in logSubscription.ReadLiveAsync(stopLogs.Token))
                {
                    await WriteAsync(ToOutput(item.Segments), stopLogs.Token);
                }
            }
            catch (OperationCanceledException) when (stopLogs.IsCancellationRequested)
            {
            }
        }, CancellationToken.None);

        try
        {
            while (await requestStream.MoveNext(context.CancellationToken))
            {
                var commandLine = requestStream.Current.CommandLine.Trim();
                if (string.IsNullOrWhiteSpace(commandLine))
                {
                    continue;
                }

                if (IsExitCommand(commandLine))
                {
                    await WriteAsync(ToOutput([new ConsoleTextSegment("Leaving remote console.")]), context.CancellationToken);
                    break;
                }

                if (TryParseHistoryCommand(commandLine, out var historyCount, out var historyError))
                {
                    if (historyError is not null)
                    {
                        await WriteAsync(ToOutput([new ConsoleTextSegment($"Error: {historyError}")]), context.CancellationToken);
                        continue;
                    }

                    var olderItems = logSubscription.ReadOlder(historyCount);
                    foreach (var item in olderItems)
                    {
                        await WriteAsync(ToOutput(item.Segments), context.CancellationToken);
                    }

                    var message = olderItems.Count == 0
                        ? "No older retained log entries."
                        : $"Loaded {olderItems.Count} older log entries.";
                    await WriteAsync(ToOutput([new ConsoleTextSegment(message)]), context.CancellationToken);
                    continue;
                }

                await ExecuteAdminCommandAsync(commandLine, WriteAsync, context.CancellationToken);
            }
        }
        catch (IOException)
        {
            // 控制台客户端非正常断开（关终端、Ctrl+C、ssh 掉线）会让请求流直接中断。
            // 这是预期情形而非故障，放任异常穿出去只会换来一屏无用堆栈。
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            // 同上：连接已被取消，正常收尾即可。
        }
        finally
        {
            await stopLogs.CancelAsync();
            await logTask;
        }
    }

    private async Task ExecuteAdminCommandAsync(
        string commandLine,
        Func<AdminConsoleOutput, CancellationToken, Task> writeAsync,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var executor = scope.ServiceProvider.GetRequiredService<AdminCommandExecutor>();
            var result = await executor.ExecuteAsync(commandLine, cancellationToken);
            if (!string.IsNullOrWhiteSpace(result.Message))
            {
                var message = result.Success ? result.Message : $"Error: {result.Message}";
                await writeAsync(ToOutput([new ConsoleTextSegment(message)]), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to execute remote admin console command.");
            await writeAsync(ToOutput([new ConsoleTextSegment($"Error: {exception.Message}", ConsoleColor.Red)]), cancellationToken);
        }
    }

    private static AdminConsoleOutput ToOutput(IReadOnlyList<ConsoleTextSegment> segments)
    {
        var output = new AdminConsoleOutput();
        foreach (var segment in segments)
        {
            var grpcSegment = new AdminConsoleTextSegment { Text = segment.Text };
            if (segment.ForegroundColor is not null)
            {
                grpcSegment.ForegroundColor = (int)segment.ForegroundColor.Value;
            }

            if (segment.BackgroundColor is not null)
            {
                grpcSegment.BackgroundColor = (int)segment.BackgroundColor.Value;
            }

            output.Segments.Add(grpcSegment);
        }

        return output;
    }

    private static bool IsExitCommand(string commandLine)
    {
        return string.Equals(commandLine, "exit", StringComparison.OrdinalIgnoreCase)
            || string.Equals(commandLine, "quit", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseHistoryCommand(
        string commandLine,
        out int count,
        out string? error)
    {
        count = DefaultRemoteHistoryCount;
        error = null;
        var tokens = AdminCommandParser.Tokenize(commandLine);
        if (tokens.Count == 0 || !string.Equals(tokens[0], "history", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (tokens.Count > 2
            || (tokens.Count == 2
                && (!int.TryParse(tokens[1], out count)
                    || count is < 1 or > MaxRemoteHistoryPageSize)))
        {
            error = $"Usage: history [count], where count is between 1 and {MaxRemoteHistoryPageSize}.";
        }

        return true;
    }
}
