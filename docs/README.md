# 文档导航

本仓维护平台核心与公开 SDK；插件业务与上游支持范围归 [Plugins 文档](https://github.com/FlappiBakuse/NexusPipeline-Plugins/blob/next/docs/README.md)。本页按读者任务与技术主题索引当前实现、操作步骤和接口参考。

## 按任务进入

| 读者或任务 | 文档入口 |
|---|---|
| 安装使用、配置或备份软件 | [用户指南](user/README.md) |
| 首次从源码编译启动 | [开发入门](getting-started/development.md) |
| 了解开发流程、编码规范与提交要求 | [贡献指南](../CONTRIBUTING.md)、[编码规范](development/coding-standards.md) |
| AI Agent 定位代码与验证层 | [AGENTS](../AGENTS.md) → [任务地图](agents/README.md) |
| 理解系统组件与数据流 | [系统架构](architecture/overview.md) |
| 选择测试、浏览器场景或性能口径 | [验证](development/validation.md)、[前端验证](development/frontend-testing.md)、[性能](development/performance.md) |
| 安装、更新、发行或排障诊断 | [维护生命周期](operations/installation.md)、[发行](operations/release.md)、[诊断](operations/diagnostics.md) |

## 主题与权威来源

下表各页面维护设计说明与约束边界；具体字段、默认值、配额及生成物最终以链接的源码、schema 和检查工具为准。

| 主题 | 主要维护位置 | 代码或机器权威 |
|---|---|---|
| 系统分层与模块边界 | [架构](architecture/overview.md) | `apps/host/Composition`、`src/core`、`src/platform` |
| 用例与跨域调用归属 | [Storage owner](architecture/storage-owners.md) | `apps/host/Control`、`src/platform` |
| 配置来源、活动进度与同步 | [配置生命周期](architecture/configuration.md) | `src/core/Configuration`、`src/platform/Configuration` |
| 普通重试与冷恢复 | [状态与重试](architecture/state-and-retry.md) | `src/core/Execution`、`src/platform/Execution` |
| 启动流程与历史按需加载 | [启动](architecture/startup.md) | `apps/host/Composition`、`Storage/Sqlite` |
| GUI、托盘与启动反馈 | [桌面启动](architecture/desktop-startup.md) | `apps/host/Desktop`、`apps/desktop` |
| 进程归属与观察 | [进程归属](architecture/process-ownership.md) | `src/platform/Processes` |
| 页面与公共组件边界 | [前端架构](architecture/frontend.md) | `apps/web/src` |
| 自动化定义、排序与交换 | [自动化](reference/automation.md) | `src/core/Automation`、`src/platform/Automation` |
| WAL 状态库、透明文件、事务、备份与回收 | [存储](reference/storage.md) | `Storage/Sqlite`、`RuntimeLayout` |
| 活动恢复额度的检索入口 | [恢复容量](reference/recovery-capacity.md) | 额度与冻结规则由[存储准入](reference/storage.md#启动与恢复准入)维护 |
| 快照、CAS、补丁与原生编辑 | [配置存储](reference/configuration-storage.md) | `src/platform/Configuration` |
| 执行计划、日志与截图 | [执行](reference/execution.md) | `src/platform/Execution` |
| worker、项目输入与目标控制 | [执行 provider](reference/execution-providers.md) | `src/platform/Extensions`、`sdk/dotnet` |
| 调度、通知与完成动作 | [调度](reference/scheduling.md) | `src/platform/Scheduling`、`src/platform/Notifications` |
| 插件信任、安装与生命周期 | [扩展](reference/extensions.md) | `src/core/Extensions`、`src/platform/Extensions` |
| 插件前端与数据端口 | [扩展前端](reference/extension-frontend.md) | SDK 与 Host frontend bridge |
| UI 属性、事件与 slot | [前端 ABI](reference/frontend-abi.md) | [ui-elements](../contracts/ui-elements.json) 及其生成物 |
| 草稿、历史窗口与媒体释放 | [Web 状态](reference/frontend-state.md) | `apps/web/src/app`、`control`、`pages` |
| 原生会话、签名与退出 | [桌面授权](reference/desktop-authorization.md) | `apps/host/Control/Http/DesktopControl.cs`、`apps/desktop` |
| 设置、即时保存与系统效果 | [设置](reference/settings.md) | `src/core/Settings`、`src/platform/Settings` |
| 秘密持久化与撤销 | [秘密](reference/secrets.md) | `src/platform/Security` |
| HTTP、CLI、MCP 访问边界 | [控制面](reference/control-http.md)、[CLI 菜单](reference/cli-menu.md) | `apps/host/Control`、`contracts/schemas/control-*.schema.json` |
| schema 与公开协议 | [契约](reference/contracts.md)、[SDK](reference/sdk.md) | `contracts/schemas`、`contracts/sdk-exports.json`、`sdk` |
| 项目编译与公开预览 | [项目编译](reference/compilation.md) | `src/platform/Extensions`、`sdk` |
| 判定脚本与系统探测 | [判定](reference/judgement.md) | `src/platform/Execution/Judgement` |
| Android 模拟器目标 | [模拟器目标](reference/emulator-targets.md) | `src/platform/Emulation`；厂商规则归 Plugins |
| 工具参数与依赖锁 | [命令参考](reference/commands.md) | `tooling`、`global.json`、原生锁 |
| 命名与文件组织 | [开发规范](development/naming.md) | 功能内聚、阅读成本、语法与契约门禁 |
| 性能优先与校验边界 | [编码规范](development/coding-standards.md) | 外部边界一次校验、六条底线与过度防御禁令 |

## 决策与版本

现有架构决策均保留可核对的背景记录：[Electron 选型](decisions/desktop-shell.md)、[资产准备](decisions/asset-preparation.md)、[秘密准备](decisions/secret-preparation.md)、[留存续办](decisions/retention-resume.md)。文档内容范围见[文档决策](decisions/documentation.md)，当前版本摘要见 [0.18.0](releases/0.18.0.md)。

此外，`tooling/application-readme.md` 为成品随包说明，`apps/desktop/README.md` 为桌面模块入口。更新发现见[发布与成品](operations/release.md#更新发现)。

## 维护规则

- `README.md` 只保留产品定位、最短使用路径、技术概览与导航；贡献流程归 `CONTRIBUTING.md`；`AGENTS.md` 只保留持续有效的执行约束和模块路由。
- 入门教程放 `getting-started`，架构与数据流放 `architecture`，开发操作与验证放 `development`，接口与格式解释放 `reference`，安装、排障与发行放 `operations`；用户操作指南留在 `user`，不要求用户先阅读内部协议。
- 文档联动遵循按影响更新原则：改公共接口核对参考页与生成权威，改模块边界核对架构与 owner，改命令核对入门与开发指南，改部署维护核对 `operations`，改用户行为核对对应用户页。
- 涉及职责、信任、持久格式或恢复策略的长期取舍，记录于 `decisions/<主题>.md`，写明背景、选择、原因、后果与当前依据。已有记录按原事实保留，不补造缺失的日期或原因。
- 当模块具备独立任务、契约或复杂生命周期时，新增模块页并接入本导航与任务地图；仅当存在独立执行规则时才增设子 `AGENTS.md`。
- schema、SDK API 清单、UI 元数据、指纹与产物清单由当前生成器产出；手写文档侧重解释用途和边界，不复制完整字段表或测试方法计数。
- 新增页面前先核对现有权威归属，跨页通过相对链接互引。迁移路径时同步更新本仓与配套仓链接；已被程序引用的兼容路径保留简短导航。
- 仓库文档只记录项目已实现的内容：当前事实须有代码或配置依据，长期边界选择归入 `decisions`。

文档分类遵循 [Diátaxis](https://diataxis.fr/) 的读者需求模型，入口与贡献分工参考 [GitHub Docs](https://github.com/github/docs)、[VS Code](https://github.com/microsoft/vscode) 与 [Kubernetes Community](https://github.com/kubernetes/community)，具体目录按本项目实际情况设置。
