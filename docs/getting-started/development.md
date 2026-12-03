# 开发环境与首次运行

本指南的目标是帮助你从 Host 源码编译并启动一个独立的本地 Test 服务，并验证控制面可用。完整的 Electron 桌面端、安装器与插件装配可在后续按需准备。

## 环境要求

完整的原生开发环境需要 Windows 11 x64、Python 3.12+、.NET 10.0 稳定版 SDK 与 Node.js / npm。CI 当前使用 Python 3.13 与 Node 24；本地前端依赖版本以 [package.json](../../apps/web/package.json) 和原生锁文件为准。

[global.json](../../global.json) 配置为从 `10.0.100` 起按 `latestFeature` 选用已安装的稳定功能带 SDK，不选择预发行版本。C# 编译选项见 [Directory.Build.props](../../Directory.Build.props)。只需准备当前任务涉及的工具链即可，纯文档修改无需配置完整原生栈。

## 准备仓外工作目录

请在 Host 仓库根目录执行以下命令，并指定一个由本轮任务独占的显式仓外目录（以下以 `C:\NexusWork\nexus-development` 为例）：

```powershell
$NexusWorkRoot = 'C:\NexusWork\nexus-development'
New-Item -ItemType Directory -Force "$NexusWorkRoot\tmp" | Out-Null
$env:TEMP = "$NexusWorkRoot\tmp"
$env:TMP = $env:TEMP
$env:PYTHONDONTWRITEBYTECODE = '1'
$env:npm_config_cache = "$NexusWorkRoot\cache\npm"
```

构建脚本会自动冻结当前源码并准备锁定依赖，所有产物与回执均输出到指定目录中。模块定位见[系统架构](../architecture/overview.md)，独立快照与工具参数见[工具命令与构建来源](../reference/commands.md)。

## 编译并启动本地 Test 服务

按[贡献指南](../../CONTRIBUTING.md)完成代码改动后，即可构建 Host 闭包（首次上手可直接基于当前源码构建）：

```powershell
python -B tooling/nexus.py build --profile test --project NexusPipeline.Host --output "$NexusWorkRoot\host"
& "$NexusWorkRoot\host\build\bin\NexusPipeline.Host\release\NexusPipeline.Host.exe" serve --runtime-root "$NexusWorkRoot\runtime" --port 58731
```

构建完成后会在输出目录生成 `build-receipt.json`。Host 启动后会持续运行，控制面监听地址为 `http://127.0.0.1:58731`。这里显式指定独立的 `--runtime-root`，避免无参数 GUI 入口把开发构建误当成已装配的正式软件。

打开另一个终端，在仓库根目录查询服务状态：

```powershell
$NexusWorkRoot = 'C:\NexusWork\nexus-development'
& "$NexusWorkRoot\host\build\bin\NexusPipeline.Host\release\NexusPipeline.Host.exe" control status --address http://127.0.0.1:58731
```

正常情况下，`stdout` 会返回当前实例的 JSON 状态；服务日志与就绪信息输出在原 Host 终端。首次只读探测不会创建账号，也不会启动任何游戏或脚本。需要停止时，请在服务终端正常结束进程，并等待后台工作退出。

## 下一步与常见排查

| 需求或现象 | 查阅入口 |
|---|---|
| Web 类型检查、组件行为与浏览器调试 | [前端验证](../development/frontend-testing.md) |
| Core 或 Storage 业务规则验证 | [定向验证](../development/validation.md) |
| 构建完整 Electron 桌面软件 | [完整软件命令](../reference/commands.md#完整软件)、[桌面模块](../../apps/desktop/README.md) |
| SDK 与官方插件开发 | [SDK 参考](../reference/sdk.md)及 Plugins 仓库开发入门 |
| 编译报错 | 检查 `build-receipt.json` 中的原生编译日志，先核对 .NET SDK 版本与锁定依赖 |
| 端口占用、未知格式或恢复阻断 | [诊断与支持材料](../operations/diagnostics.md)、[按症状排障](../user/troubleshooting.md) |

如果遇到端口被占用，请先确认该端口归属哪个实例，再换用明确空闲的端口并同步修改查询地址。若数据库准入失败，请完整保留原 `runtime` 目录及回滚日志，切勿通过删除数据来换取空实例启动。
