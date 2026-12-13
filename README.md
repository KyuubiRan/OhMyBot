# OhMyBot

.NET 10 多平台机器人核心、宿主与 Gateway。

本仓库包含平台无关的 Core、可执行 Host、跨进程 Contracts、Telegram/QQ Gateway、OneBot V11 和 QQ 官方 Bot 协议库以及插件公共 API。具体集成插件已经拆分到独立仓库：

- 公开插件仓库：<https://github.com/KyuubiRan/OhMyBot.Plugins>

## 项目结构

- `OhMyBot.Core`：用户、身份、权限、路由、命令、数据库和平台渲染。
- `OhMyBot.Core.Host`：gRPC、配置、数据库迁移、管理控制台和插件运行时。
- `OhMyBot.Plugin.Abstractions` / `OhMyBot.Plugin.Commanding`：Host 与插件共享的稳定 API。
- `OhMyBot.Contracts`：gRPC、DTO 和消息事件契约。
- `OhMyBot.TelegramGateway` / `OhMyBot.QQGateway`：平台接入层。
- `OhMyBot.OneBotV11`：QQ Gateway 使用的 OneBot V11 协议库。
- `OhMyBot.QQBot`：独立 QQ 官方 API v2 协议库，提供 Access Token、REST 消息接口、事件模型和 Ed25519 Webhook 验签。
- `OhMyBot.Tests`：Core、Host、Gateway 和协议测试。

## 构建与测试

```bash
dotnet build OhMyBot.slnx
dotnet test OhMyBot.Tests/OhMyBot.Tests.csproj
```

项目输出统一位于：

```text
build/<ProjectName>/bin/<Configuration>/<TargetFramework>/
build/<ProjectName>/obj/<Configuration>/<TargetFramework>/
```

## 启动 Core Host

把 `OhMyBot.Core.Host/appsettings.template.json` 复制为 `appsettings.json` 并填写配置，然后执行：

```bash
dotnet run --project OhMyBot.Core.Host/OhMyBot.Core.Host.csproj
```

Host 以自己的构建输出目录作为 content root。配置、`routes/route.json`、`.plugin-cache` 和 `Plugins/` 都按 Debug/Release 隔离在 Host 输出中。

连接已经运行的管理控制台：

```bash
dotnet run --project OhMyBot.Core.Host/OhMyBot.Core.Host.csproj -- --remote-console
```

远程控制台连接时默认回放最近 100 条日志。输入 `history` 可继续加载前 100 条，或用 `history <数量>` 指定本次加载条数（1-1000）。

## QQ 官方 Bot 接入

独立协议库与统一网关的配置分别见 [QQBot](OhMyBot.QQBot/README.md) 和 [QQGateway](OhMyBot.QQGateway/README.md)。`QQ:Mode` 可选 `OneBot`、`Official`、`Both`，默认保留原 OneBot 行为。官方模式使用独立的 `QqOfficial` 平台及 AppID 范围的 OpenID，通过原生按钮复用 TG 面板的行列与 Core 回调，并支持数字菜单降级。需要合并账号时仍通过 `/link` 显式绑定；控制台 `user`、`pushmsg` 的平台参数接受 `qqofficial`。

新路由默认可包含 `QQOfficial`；已有 `routes/route.json` 的平台白名单会继续生效。为现有命令开放官方 QQ 时，在对应 `supportPlatforms` 数组显式追加 `QQOfficial`，同时确保插件声明支持 `PluginSupportedPlatforms.QQOfficial` 或 `All`。仅声明 `QQ` 的 OneBot 专用插件不会自动开放到官方 QQ；已有插件需用新的公共 API 重新构建后才能获得 `All` 的新增平台标记。

Core 新增独立官方 QQ 通知投递地址，数据库升级使用生成的 `AddQQOfficialNotificationEndpoints` migration，仅增加两个可空列；在部署新 Core 前备份数据库并与网关、插件公共程序集一起升级。真实联调还需要开发者平台的 AppID/AppSecret 和匹配接入方式的网络配置。

## 插件开发

建议使用相邻目录布局：

```text
OhMyBot/
├── OhMyBot/
├── OhMyBot.Plugins/
└── OhMyBot.PrivatePlugins/
```

插件仓库默认通过 `../OhMyBot` 引用公共项目。插件构建完成后会自动部署到：

```text
OhMyBot/build/OhMyBot.Core.Host/bin/<Configuration>/net10.0/Plugins/<PluginName>/
```

已有 `pluginsettings.json` 不会被覆盖。控制台使用 `plugin ...`，bot 使用仅 Owner 可见的 `/plugin ...`；两者都支持 `list`、`status <id>`、`reload <id|all>`、`disable <id>` 和 `enable <id>`。

Owner 可在私聊中使用 `/task`（别名 `/tasks`、`/taskctl`）打开定时任务按钮面板，查看插件归属、Cron、下次调度、最近执行结果与脱敏后的错误详情。列表按插件分组，每页 10 项，任务名省略重复的插件前缀；点击每行 5 个的数字按钮进入详情，编号跨页连续。底部按“上一页、刷新、下一页”排列，不存在的翻页按钮不显示。详情支持执行一次、取消本次执行、启用或禁用后续调度；禁用不会取消当前执行，手动执行也不受启用开关限制。QQ 使用同一面板转换出的编号菜单。

任务启用状态、最后执行记录和最近错误保存在 Host 工作目录的 `managed-task-state.json`，更新时须保留此文件。Host 意外退出时尚未结束的执行会在下次启动后显示为“执行中断”，不会被算作成功。历史记录从此功能启用后开始收集，插件在单账号失败后继续处理其他账号时仍会记录部分失败。控制台的 `taskctl` 命令继续可用。

可以在 Host 的 `appsettings.json` 中持久化配置不应加载的插件：

```json
{
  "PluginRuntime": {
    "DisabledPluginIds": [
      "com.example.plugin"
    ]
  }
}
```

禁用的插件仍会显示为 `Disabled`，但不会创建实例、注册组件或执行插件 migration。控制台的 `enable/disable` 指令会立即加载或卸载插件，并把状态原子写入 `plugin-runtime-state.json`；该状态文件在下次启动时覆盖模板配置。直接修改 `appsettings.json` 中的列表则需要重启 Host。

## 运行依赖

- .NET 10
- PostgreSQL 15+
- Redis 7+（可选，留空时使用进程内缓存）
- RabbitMQ
- NapCat / OneBot v11（仅 QQ Gateway）

不支持 NativeAOT。
