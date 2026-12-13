# QQ 官方机器人协议库

`.NET 10` 独立 C# 实现，依据 [QQ 官方 OpenAPI v2 文档](https://bot.q.qq.com/wiki/develop/api-v2/) 编写。与 `OhMyBot.OneBotV11` 平级，不依赖 OhMyBot Core、Gateway 或插件。

当前提供：

- AppID/AppSecret 换取 Access Token；并发调用共享刷新，默认在过期前 30 秒刷新，使用官方 60 秒重叠窗口；同时兼容字符串和数字形式的 `expires_in`。
- 单聊、群聊、子频道、频道私信发消息及撤回；文本、Markdown、内嵌键盘、引用、富媒体的请求模型。
- 单聊/群聊媒体 URL 上传、二进制字段上传、分片预上传及分片完成/合并接口。
- 机器人资料、频道/子频道查询、频道私信会话创建、互动事件确认，以及受同源限制的 `SendAsync<T>` 扩展入口。
- 保留未知字段和未知事件的事件模型；Webhook 的 AppID 检查、原始字节 Ed25519 验签、时间窗、op13 地址验证和 op12 ACK。
- 可选 WSS 事件连接，支持 Identify、心跳、Resume、分片配置和退避重连；与 Webhook 共用 `QQBotEvent`。

## HTTP 使用

```csharp
using OhMyBot.QQBot;

using var bot = QQBotClient.Create(new QQBotClientOptions
{
    AppId = Environment.GetEnvironmentVariable("QQ_BOT_APP_ID")!,
    AppSecret = Environment.GetEnvironmentVariable("QQ_BOT_APP_SECRET")!
});

var sent = await bot.SendC2CMessageAsync(userOpenId, new QQBotMessageRequest
{
    Content = "你好",
    MessageId = incomingMessageId,
    MessageSequence = 1
}, cancellationToken);
```

调用方可传入自己的 `HttpClient` 以复用连接池、代理或 fake handler；该客户端由调用方释放，**必须设置 `HttpClientHandler.AllowAutoRedirect = false`**。`QQBotClient.Create` 创建的客户端默认禁用跳转并由 SDK 释放。SDK 遵循正常环境/系统代理配置，不硬编码代理。

业务失败可能返回 HTTP 200：SDK 同时检查 `code`/`err_code`，抛出 `QQBotApiException`，公开 HTTP 状态、数值错误码和受格式约束的 TraceID。异常消息不包含任意上游响应正文或凭据。鉴权失败会清除被拒绝的缓存凭证，供下一次调用重新获取；当前请求不会被 SDK 自动重发。特别是发送成功但响应丢失时，调用方应使用相同 `msg_id`/`msg_seq` 及业务状态判断，不能盲目创建新的发送序号。

子频道和频道私信使用频道消息结构，发送时省略 QQ 单聊/群聊专有的 `msg_type`/`msg_seq`。`Image` 可发送公网图片 URL；子频道另有 `SendChannelImageAsync` 通过官方 `file_image` multipart 字段发送本地图片。频道私信文档只声明 JSON，SDK 不推断其支持本地图片 multipart。不能把单聊/群聊的 `Media.FileInfo`、输入中或召回字段直接用于频道。

尚未专门包装的接口可通过 `SendAsync<T>(HttpMethod, "v2/...", body, cancellationToken)` 调用；它拒绝跨源地址、网络路径、路径穿越和 fragment。扩展字段可用请求模型的 `AdditionalData`，原始事件 `Data` 和响应扩展字段均保留。所有 OpenID 保持为不透明字符串；跨 AppID 身份隔离由网关/Core 处理。

## Webhook

```csharp
var processor = new QQBotWebhookProcessor(appId, appSecret);
var result = processor.Process(rawUtf8Body,
    appIdHeader, signatureTimestampHeader, ed25519SignatureHeader);

// Event 非空时：先可靠接纳事件，再返回 result.StatusCode / result.ResponseBody。
// 队列满或暂时无法接纳，应返回非 2xx 让平台重试，不能先 ACK 后丢弃。
```

`Process` 不执行机器人业务。无签名头的 op13 地址验证按官方流程支持，但 `event_ts` 必须在时间窗内；挑战字符串不能以 JSON 对象/数组开头或包含控制字符，避免提供可用于伪造 Dispatch 的签名 oracle。普通事件必须同时有正确的 `X-Bot-Appid`、`X-Signature-Timestamp`、`X-Signature-Ed25519`。默认时间窗为 5 分钟，默认 Body 上限 1 MiB，均可通过 `QQBotWebhookOptions` 设置。

重试去重和业务执行可靠性由宿主负责。回调握手和验签使用官方公钥/握手固定向量测试；当前 `sign.html` 打印的普通事件签名与其打印的 Body 字节不匹配，因此普通事件的原始字节向量另用 Go 标准库 `crypto/ed25519` 独立复核，SDK 不会为匹配这个错误示例而修改验签算法或重排 Body。

## 可选 WebSocket

```csharp
var socket = new QQBotWebSocketClient(bot, new QQBotWebSocketOptions
{
    Intents = QQBotIntents.GroupAndC2C | QQBotIntents.PublicGuildMessages | QQBotIntents.DirectMessages
});
await socket.RunAsync(AcceptEventAsync, cancellationToken);
```

`AcceptEventAsync` 由宿主提供：事件成功接纳后再完成任务；暂时无法接纳时抛出异常，让连接重试并从最后成功接纳的序号恢复。委托必须尊重收到的 `CancellationToken`；传输取消等待无法终止忽略取消的用户任务。宿主仍需持久化业务状态并统一处理 Webhook/WSS 的重复推送。传输同时维护心跳和事件处理，断线采用有上限的退避，鉴权握手有超时，控制台或通知业务不放进协议库。

Intents 必须与 Bot 的实际权限一致，公域与私域频道消息位不可同时开启；分片为 `ShardId`/`ShardCount`。SDK 从 `GetGatewayAsync` 获取接入地址，再通过 `GetAccessTokenAsync` 获取当前凭证；凭证发送到 WSS 鉴权帧，不放进 URL。频道发送文档要求机器人保持 WebSocket 在线，调用频道消息接口时应同时维护此连接。

## 富媒体与接口边界

媒体上传可指定 `Url`、`FileData`、`UploadId` 三者之一，二进制/分片合并需 `FileName`；文件大小、格式、权限和发送额度仍由平台校验。分片预上传返回的预签名 URL 应使用**不携带 QQ Authorization 的独立 HTTP 请求**进行 PUT，随后调用分片完成和媒体合并接口；这些跨源 URL 不能传给 SDK 的同源 `SendAsync`。

官方富媒体概述列出的原生图片包括 JPG、PNG、GIF、WebP、BMP；ICO、TIFF、AVIF 等其他格式应按 `file_type=4` 文件上传到单聊/群聊，不能仅凭 `image/*` MIME 当作原生图片。子频道 `file_image` 只提供图片字段，没有普通文件字段；本地非图片文件和频道私信本地附件应在宿主中明确提示能力限制。官方预上传文档的 `md5_10m` 明确按文件前 **10002432 字节**计算，不是 10 MiB。

本库封装常用接入链路，不声称已经为官方所有管理接口提供专门方法。发送渠道的权限、主动/被动消息配额和 `msg_id` 时效以当前官方文档及平台返回为准；SDK 不把官方私聊/频道用户 ID 当作普通 QQ 号。

协议参考：

- [访问凭证](https://bot.q.qq.com/wiki/develop/api-v2/dev-prepare/access-token.html)
- [调用指南与身份机制](https://bot.q.qq.com/wiki/develop/api-v2/dev-prepare/api-call-guide.html)
- [事件及回调](https://bot.q.qq.com/wiki/develop/api-v2/dev-prepare/interface-framework/event-emit.html)
- [签名算法](https://bot.q.qq.com/wiki/develop/api-v2/dev-prepare/interface-framework/sign.html)
- [单聊消息](https://bot.q.qq.com/wiki/develop/api-v2/autogen/api/v2_users_user_openid_messages.post.html)
- [群聊消息](https://bot.q.qq.com/wiki/develop/api-v2/autogen/api/v2_groups_group_openid_messages.post.html)
- [富媒体](https://bot.q.qq.com/wiki/develop/api-v2/server-inter/message/rich-media.html)
- [子频道消息](https://bot.q.qq.com/wiki/develop/api-v2/server-inter/channel/message/send.html)
- [频道私信](https://bot.q.qq.com/wiki/develop/api-v2/server-inter/channel/message/dms.html)
