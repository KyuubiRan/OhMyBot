# QQGateway

一个入口支持 OneBot V11 与 QQ 官方 Bot API v2。`QQ:Mode` 支持：

| 模式 | 行为 |
| --- | --- |
| `OneBot` | 默认模式，保留现有 NapCat 接入、数字菜单与好友/群申请审批，不启动官方 HTTP 服务 |
| `Official` | 只启动官方机器人，不连接 NapCat |
| `Both` | 同进程运行两套适配器，分别使用各自身份、实例、菜单和通知队列 |

旧配置未填写 `QQ:Mode` 时继续使用 OneBot。也可以用同一个程序分别启动不同模式的独立进程。

## 配置与运行

从 `appsettings.template.json` 创建本机 `appsettings.json`，保持 Core 访问令牌与现有部署一致。同机 Core 会自动分发共享令牌。官方模式配置示例：

```json
{
  "QQ": { "Mode": "Official" },
  "QQOfficial": {
    "AppIdFile": "~/.keys/qq_bot_appid.txt",
    "AppSecretFile": "~/.keys/qq_bot_secret.txt",
    "BotInstanceId": "qq-official-default",
    "WebSocketEnabled": true,
    "KeyboardMode": "Native",
    "RecallReplacedPanels": true
  }
}
```

`AppId`、`AppSecret` 也可直接通过环境变量配置，显式值优先于凭据文件。实际配置和密钥不随发布包分发。

```sh
dotnet run --project OhMyBot.QQGateway/OhMyBot.QQGateway.csproj -- --QQ:Mode Official
```

官方 API 使用 `https://api.bot.qq.com/`，Token 自动获取与刷新。WebSocket 可以在无公网回调地址时接收事件；需要在开放平台为应用开放对应的消息事件权限。群聊/C2C 与交互事件默认使用各自 Intents；频道消息需另外开启频道 Intents。

使用 Webhook 时，默认端点为 `http://127.0.0.1:5210/qq/webhook`，由公网 HTTPS 反向代理转发，保持原始请求字节与签名头。WebSocket 和 Webhook 进入相同的去重、有界队列。`/healthz` 只表示进程存活。

## 按钮与功能

官方模式使用原生 Markdown 键盘，保留 TG 面板的按钮标签和行列。任务列表沿用每页十项、两行五列数字按钮以及独立导航行，不存在的上一页/下一页不显示。任务详情、执行/取消、启用/禁用、错误详情和错误翻页调用同一套 Core 逻辑。

按钮 `INTERACTION_CREATE` 通过 Core 的现有回调存储和权限判断，不把按钮显示权限当作服务端授权。超出官方每条消息 5 行 × 5 列的布局拆成多个键盘消息，保留全部按钮。普通文本按平台长度限制分段，菜单绑定到实际发送成功的消息。

动态自定义 Markdown/按钮需要应用在开放平台获得相应权限。无此权限的部署可显式配置 `QQOfficial:KeyboardMode=Numbered` 使用原来的数字菜单；不通过重复重发发送请求猜测权限。

| 当前功能 | 官方模式 |
| --- | --- |
| Core 命令、help、link、info、权限管理 | 复用 Core，官方身份按 AppID 隔离 |
| owner 插件和任务管理、错误堆栈、任务开关和运行控制 | 原生按钮进入同一处理器 |
| Kuro、Mihoyo、Skland、AiRouter 等业务面板与账号操作 | 复用现有插件与回调 |
| 通知、订阅、进度提示 | 使用独立官方 QQ 投递地址与队列，交互通知保留按钮 |
| 图片转换、图片/文件发送 | 使用官方媒体上传与附件通道；QQ 没有 TG 的贴纸格式语义时按图片/文件发送 |
| NapCat 人类 QQ 账号的好友/入群审批 | 官方 Bot 没有等价的人类 QQ 账号审批接口，继续由 OneBot 模式提供 |

官方模式的按钮切页发送新的面板，后续交互仍由 Core 校验。主动消息权限、被动回复有效期及数量以平台返回为准，不借用旧消息 ID 伪装主动通知。

### 自动撤回旧面板

`QQOfficial:RecallReplacedPanels` 默认为 `false`。如上例设为 `true` 并重启 QQGateway 后，在单聊或群聊点击原生按钮时，网关会在新面板发送成功且菜单绑定完成后，尝试撤回这次点击的旧面板。改回 `false` 并重启即可保留所有面板。

网关只根据本进程发送过的按钮、会话和操作者定位原消息。旧面板已满两分钟、网关重启后无法匹配、只返回文字结果或新面板发送失败时，保留原消息。撤回失败不重发新面板。通知、进度、普通消息、编号菜单和频道不参与自动撤回。详见[单聊撤回](https://bot.q.qq.com/wiki/develop/api-v2/autogen/api/v2_users_user_openid_messages_message_id.delete.html)和[群聊撤回](https://bot.q.qq.com/wiki/develop/api-v2/autogen/api/v2_groups_group_openid_messages_message_id.delete.html)。

本地图片/文件结果在 QQ 单聊和群聊中使用媒体上传；ICO、TIFF、AVIF 等非平台原生图片类型按文件发送。文字子频道仅发送接口明确支持的图片，频道私信没有已确认的本地附件上传接口，会明确提示改用 QQ 单聊或群聊。进度提示按原命令的消息/事件被动回复，节流并为最终结果保留回复额度。

现有 `routes/route.json` 的白名单保持不变。为已有命令启用官方模式时，在对应 `supportPlatforms` 中加入 `QQOfficial`，插件也须声明支持该平台。仅支持 OneBot 的审批插件不会自动暴露给官方机器人。

## 从 OneBot 迁移

1. 先备份数据库。旧 QQ 使用 QQ 号，官方 QQ 使用 `qqbot:<AppID>:user:<OpenID>`，频道用户使用 `qqbot:<AppID>:guild-user:<ID>`。不同平台、不同 AppID 独立建档。管理命令使用完整的官方用户标识，可通过 `/info` 查看。
2. 在已关联原账号的 Telegram 私聊发送 `/link`，再于官方机器人私聊发送 `/link <令牌>`。令牌默认 5 分钟有效，只应在自己的两个账号间使用。仅绑定旧 QQ 的用户应在停用 OneBot 前完成绑定。绑定成功后可继续使用原账号权限和插件账号。
3. 在官方 QQ 私聊通过 `/notify` 开启通知。旧 QQ 会话地址不能用于官方机器人。仅运行 Telegram 和官方 QQ 时，可将 Core 的 `Notifications:DeliveryPlatforms` 设为 `Telegram, QQOfficial`，暂停向旧 QQ 队列投递订阅通知，保留原订阅记录。默认值为 `All`。

### 指定授权对象

官方 QQ 的 `/setpriv` 不接受裸 QQ 号或昵称。管理员可在群里 @ 机器人，输入 `/setpriv` 并用 QQ 的 @ 功能选中一位成员。也可回复机器人在当前会话中收到过的消息，或输入 `/setpriv` 加上对方通过同一个机器人 `/info` 查到的完整 UID。确认面板上的 UID 后再选择权限。

网关按[单聊事件](https://bot.q.qq.com/wiki/develop/api-v2/autogen/event/c2c_message_create.html)的 `user_openid`、[群消息事件](https://bot.q.qq.com/wiki/develop/api-v2/autogen/event/group_message_create.html)的 `member_openid` 和[频道事件](https://bot.q.qq.com/wiki/develop/api-v2/server-inter/channel/message/event.html)的 `author.id` 识别发件人。群聊的 @ 参数需要与事件中的单个成员匹配。[按钮事件](https://bot.q.qq.com/wiki/develop/api-v2/autogen/event/interaction_create.html)的操作者和被授权的成员分别校验。

## 多模式配置

`Both` 使用顶层 `BotInstanceId` 配置 OneBot、`QQOfficial:BotInstanceId` 配置官方机器人。共用 `RabbitMQ` 连接信息，但官方不会继承 OneBot 的 `NotificationQueue`/`NotificationRoutingKey`；需要定制时使用 `QQOfficial:RabbitMQ`。

协议库见 [QQBot](../OhMyBot.QQBot/README.md)。

## 验证

```sh
dotnet build OhMyBot.slnx
dotnet test OhMyBot.slnx
```

协议测试使用公开固定向量、fake transport 和本地服务。真实按钮的显示仍需在有权限的应用和 QQ 客户端上验证。
