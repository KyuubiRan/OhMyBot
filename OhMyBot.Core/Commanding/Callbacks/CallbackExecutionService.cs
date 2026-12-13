using Microsoft.Extensions.Logging.Abstractions;
using OhMyBot.Contracts.Grpc;
using OhMyBot.Core.Commanding.Commands;
using OhMyBot.Core.Commanding.Notifications;
using OhMyBot.Core.Infrastructure.Identity;
using OhMyBot.Core.Infrastructure.Messaging;

namespace OhMyBot.Core.Commanding.Callbacks;

public sealed class CallbackExecutionService
{
    private readonly CoreIdentityService _identityService;
    private readonly CallbackActionStore _actionStore;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly PluginCallbackRegistry _pluginCallbacks;
    private readonly PluginNotificationSourceRegistry _notificationSources;
    private readonly NotificationCommandDslProvider _notificationProvider;
    private readonly ILogger<CallbackExecutionService> _logger;
    private readonly ICommandProgressPublisher? _progressPublisher;
    private readonly TaskCommandDslProvider? _taskProvider;

    public CallbackExecutionService(
        CoreIdentityService identityService,
        CallbackActionStore actionStore,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        PluginCallbackRegistry? pluginCallbacks = null,
        PluginNotificationSourceRegistry? notificationSources = null,
        NotificationCommandDslProvider? notificationProvider = null,
        ILogger<CallbackExecutionService>? logger = null,
        ICommandProgressPublisher? progressPublisher = null,
        TaskCommandDslProvider? taskProvider = null)
    {
        _identityService = identityService;
        _actionStore = actionStore;
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _pluginCallbacks = pluginCallbacks ?? new PluginCallbackRegistry();
        _notificationSources = notificationSources ?? new PluginNotificationSourceRegistry();
        _notificationProvider = notificationProvider ?? new NotificationCommandDslProvider(actionStore, _notificationSources);
        _logger = logger ?? NullLogger<CallbackExecutionService>.Instance;
        _progressPublisher = progressPublisher;
        _taskProvider = taskProvider;
    }

    public async Task<CommandResponse> ExecuteAsync(
        CallbackRequest request,
        CancellationToken cancellationToken = default)
    {
        var identity = await _identityService.ResolveIdentityAsync(new CommandRequest
        {
            Platform = request.Platform,
            BotInstanceId = request.BotInstanceId,
            ChatId = request.ChatId,
            UserId = request.UserId,
            MessageId = request.MessageId,
            ChatType = request.ChatType
        }, cancellationToken);

        var action = await _actionStore.GetAsync(request.Payload, cancellationToken);
        if (action is null)
        {
            return PluginCallbackResponses.Noop(identity);
        }

        // 按钮只在生成它的那个会话里有效：拿到 payload 也不能在别的群/私聊里重放。
        if (!string.Equals(action.ChatId, request.ChatId, StringComparison.Ordinal))
        {
            return PluginCallbackResponses.Error(identity, request.MessageId, "这个按钮不属于当前会话。");
        }

        if (action.RequireOriginalSender
            && !string.Equals(action.SenderId, request.UserId, StringComparison.Ordinal))
        {
            return PluginCallbackResponses.Error(identity, request.MessageId, "这个按钮只能由原发起用户操作。");
        }

        if (action.CoreUserId != identity.CoreUserId)
        {
            return PluginCallbackResponses.Error(identity, request.MessageId, "当前账号无权操作这个按钮。");
        }

        await _actionStore.RemoveAsync(request.Payload, cancellationToken);
        var commandRequest = new CommandRequest
        {
            Platform = request.Platform,
            BotInstanceId = request.BotInstanceId,
            ChatId = request.ChatId,
            UserId = request.UserId,
            MessageId = request.MessageId,
            ChatType = request.ChatType
        };
        var progress = _progressPublisher is null
            ? null
            : new CommandProgressReporter(
                commandRequest,
                _progressPublisher,
                request.Platform == BotPlatform.Telegram ? request.MessageId : null,
                request.Platform == BotPlatform.QqOfficial && !string.IsNullOrWhiteSpace(request.CallbackQueryId)
                    ? request.CallbackQueryId : null);
        var context = new CommandContext(commandRequest, identity, _timeProvider.GetTimestamp(), cancellationToken)
        {
            Progress = progress
        };

        // 回调走的是和命令完全独立的入口（ExecuteCallback / ExecuteQqMenuSelection），
        // 这里不兜底的话，插件抛出的异常会一路穿到 gRPC，Core 侧只留一条 Unhandled exception，
        // 而用户看到的是网关自己现编的错误 id —— 那个 id 在 Core 日志里根本搜不到。
        // 所以此处的两级 catch 必须和 CommandExecutionService 保持同一套语义。
        try
        {
            if (_pluginCallbacks.TryGet(action.ActionType, out var pluginHandler))
            {
                var response = await pluginHandler.ExecuteAsync(
                    action.ActionType,
                    context,
                    action,
                    request.MessageId,
                    cancellationToken);
                return progress?.ApplyTo(response) ?? response;
            }

            var builtInResponse = action.ActionType switch
            {
                "notify-type-select" => await ExecuteNotifyTypeSelectAsync(context, action, request.MessageId, cancellationToken),
                "notify-category-select" => await ExecuteNotifyCategorySelectAsync(context, action, request.MessageId, cancellationToken),
                "notify-account-toggle" => await ExecuteNotifyAccountToggleAsync(context, action, request.MessageId, cancellationToken),
                "notify-back" => await _notificationProvider.BuildRootAsync(context, request.MessageId, cancellationToken),
                "setpriv-apply" => await ExecuteSetPrivilegeApplyAsync(context, action, request.MessageId, cancellationToken),
                TaskCommandDslProvider.CallbackActionType => await ExecuteTaskManagementAsync(context, action, request.MessageId),
                _ => PluginCallbackResponses.Error(identity, request.MessageId, "未知按钮操作或对应插件未加载。")
            };
            return progress?.ApplyTo(builtInResponse) ?? builtInResponse;
        }
        catch (CommandUserException exception)
        {
            _logger.LogInformation(
                "Callback rejected. errorCode={ErrorCode}, action={ActionType}, user={UserId}, platform={Platform}, chat={ChatId}, reason={Reason}",
                exception.ErrorCode,
                action.ActionType,
                request.UserId,
                request.Platform,
                request.ChatId,
                exception.Message);
            var response = PluginCallbackResponses.Error(identity, request.MessageId, exception.Message, exception.ErrorCode);
            return progress?.ApplyTo(response) ?? response;
        }
        catch (Exception exception)
        {
            var errorId = Guid.NewGuid().ToString("N")[..6];
            _logger.LogError(
                exception,
                "Callback handler failed. errorId={ErrorId}, action={ActionType}, user={UserId}, platform={Platform}, chat={ChatId}.",
                errorId,
                action.ActionType,
                request.UserId,
                request.Platform,
                request.ChatId);
            var response = PluginCallbackResponses.Error(
                identity,
                request.MessageId,
                $"操作失败，请稍后重试。（错误 id: {errorId}）",
                "CallbackHandlerFailed");
            return progress?.ApplyTo(response) ?? response;
        }
    }

    private async Task<CommandResponse> ExecuteTaskManagementAsync(CommandContext context, CallbackAction action, string editMessageId)
    {
        if (_taskProvider is not null)
            return await _taskProvider.ExecuteCallbackAsync(context, action, editMessageId);
        await using var scope = _scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TaskCommandDslProvider>()
            .ExecuteCallbackAsync(context, action, editMessageId);
    }

    private async Task<CommandResponse> ExecuteNotifyTypeSelectAsync(
        CommandContext context,
        CallbackAction action,
        string editMessageId,
        CancellationToken cancellationToken)
    {
        var data = CallbackActionStore.ReadData<NotificationTypeCallbackData>(action);
        if (data is null || !_notificationSources.TryGet(data.Type, out var source))
        {
            return PluginCallbackResponses.Error(context.Identity, editMessageId, "未知订阅类型或对应插件未加载。");
        }

        if (!PluginNotificationSourceAccess.CanManage(source, context))
        {
            return PluginCallbackResponses.Error(context.Identity, editMessageId, "当前账号无权管理这类通知。");
        }

        return await source.BuildAccountPanelAsync(context, editMessageId, cancellationToken);
    }

    private async Task<CommandResponse> ExecuteNotifyCategorySelectAsync(
        CommandContext context,
        CallbackAction action,
        string editMessageId,
        CancellationToken cancellationToken)
    {
        var data = CallbackActionStore.ReadData<NotificationCategoryCallbackData>(action);
        if (data is null)
        {
            return PluginCallbackResponses.Error(context.Identity, editMessageId, "通知分类数据无效。");
        }

        return await _notificationProvider.BuildCategoryAsync(
            context,
            data.CategoryId,
            editMessageId,
            cancellationToken);
    }

    private async Task<CommandResponse> ExecuteNotifyAccountToggleAsync(
        CommandContext context,
        CallbackAction action,
        string editMessageId,
        CancellationToken cancellationToken)
    {
        var data = CallbackActionStore.ReadData<NotificationAccountCallbackData>(action);
        if (data is null || !_notificationSources.TryGet(data.Type, out var source))
        {
            return PluginCallbackResponses.Error(context.Identity, editMessageId, "未知订阅类型或对应插件未加载。");
        }

        if (!PluginNotificationSourceAccess.CanManage(source, context))
        {
            return PluginCallbackResponses.Error(context.Identity, editMessageId, "当前账号无权管理这类通知。");
        }

        return await source.ToggleAsync(
            context,
            data.AccountId,
            data.ToggleAll,
            editMessageId,
            cancellationToken);
    }

    private async Task<CommandResponse> ExecuteSetPrivilegeApplyAsync(
        CommandContext context,
        CallbackAction action,
        string editMessageId,
        CancellationToken cancellationToken)
    {
        var data = CallbackActionStore.ReadData<SetPrivilegeCallbackData>(action);
        if (data is null || data.Platform != context.Identity.Platform
            || data.Platform == BotPlatform.QqOfficial && !QqOfficialUserId.IsSameApp(context.Identity.PlatformUserId, data.Uid))
        {
            return PluginCallbackResponses.Error(context.Identity, editMessageId, "按钮数据无效。");
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SetPrivilegeService>();
        var result = await service.SetAsync(
            context.Identity.CoreUserId,
            context.Identity.Privilege,
            data.Platform,
            data.Uid,
            data.Privilege,
            cancellationToken);
        if (result.IsNotFound)
        {
            return PluginCallbackResponses.Error(context.Identity, editMessageId, "未找到指定用户。");
        }

        if (result.IsForbidden || !result.Success || result.Target is null)
        {
            return PluginCallbackResponses.Error(context.Identity, editMessageId, "无权设置该用户权限。");
        }

        var response = CommandResponses.Text(
            $"`{result.Target.DisplayName}` 权限更新: `{SetPrivilegeService.FormatPrivilege(result.Before)}` -> `{SetPrivilegeService.FormatPrivilege(result.After)}`",
            context);
        response.AsTelegramEdit(editMessageId);
        return response;
    }
}
