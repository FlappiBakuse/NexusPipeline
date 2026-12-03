# NexusPipeline

NexusPipeline 是一款面向 Windows 11 x64 的本地自动化管理工具，用于统一管理脚本、账号配置、运行队列、定时日程、日志、截图与插件。Electron 桌面端与浏览器共用同一套 Vue 界面，所有业务操作均经由 Host 的受控入口执行。

当前源码面向 0.18 系列，详细实现见[文档导航](docs/README.md)，版本说明见 [0.18.0](docs/releases/0.18.0.md)。0.17 与 0.18 使用独立的安装目录和实例数据，升级时请保留原有版本与数据。

## 开始使用

1. 参考[安装与启动](docs/user/install.md)获取完整安装包，完成后双击应用目录下的 `NexusPipeline.exe`。
2. 按照[第一次运行](docs/user/quickstart.md)添加脚本、建立账号绑定并预览运行计划。
3. 运行结束后，在[运行历史](docs/user/history.md)中查看结果、日志与截图。

如需从源码启动，请查阅[开发环境与首次运行](docs/getting-started/development.md)，在仓外构建槽中编译并运行独立的 Test 实例。

## 技术栈与文档入口

后端基于 C# / .NET 10，采用 SQLite 八库状态组；Web 端采用 TypeScript / Vue 3 / Vite；桌面端封装锁定版本的 Electron。Python 工具链负责源码快照、构建、验证与发行流程。插件通过独立的 .NET 与前端 SDK 接入。

| 需求 | 文档入口 |
|---|---|
| 安装使用、备份或排障 | [用户指南](docs/user/README.md) |
| 参与开发与贡献 | [CONTRIBUTING](CONTRIBUTING.md) |
| 查阅架构、模块与接口参考 | [文档导航](docs/README.md) |
| 使用 AI Agent 协作开发 | [AGENTS](AGENTS.md) → [任务地图](docs/agents/README.md) |
| 开发或查阅官方插件 | [NexusPipeline-Plugins](https://github.com/FlappiBakuse/NexusPipeline-Plugins) |

许可证详情见 [LICENSE](LICENSE)。
