# 系统架构与业务所有权

NexusPipeline 在单个 Windows 实例内统一管理自动化定义、账号配置、任务执行、定时调度、历史记录与插件扩展。进程入口从 [Program.cs](../../apps/host/Program.cs) 分派至桌面启动、后台服务、CLI 或维护任务；[ApplicationHost](../../apps/host/Composition/ApplicationHost.cs) 负责组装实例租约、状态数据库、启动恢复、领域服务与控制面。

```mermaid
flowchart LR
  Web[Web / Electron] --> Control[Host HTTP / CLI / MCP]
  Control --> UseCases[应用用例与 Core ports]
  UseCases --> Platform[Platform 适配与领域流程]
  Platform --> State[透明数据文件与单库 WAL]
  Platform --> Effects[Windows / 网络 / 插件]
```

运行时调用由控制入口进入应用用例，再经具体适配器执行持久化与外部副作用；各工程的编译依赖以[解决方案](../../NexusPipeline.slnx)与项目引用为准。

## 组件与目录划分

| 组件 | 路径 | 职责与边界 |
|---|---|---|
| Core | `src/core` | 纯领域规则、应用用例与 ports；不依赖 Host、Platform、wire DTO、SQLite 或 UI |
| Platform | `src/platform` | SQL、文件、Windows 原生能力、网络与扩展适配；`Storage` 同时承载部分领域编排流程 |
| Host | `apps/host/Composition`、`Control`、`Lifecycle` | 组合根、HTTP/CLI/MCP 入口、权限控制、服务与实例生命周期 |
| Web | `apps/web/src` | Vue 页面、类型化 control client、公共自定义元素、草稿与资源管理 |
| Desktop | `apps/desktop`、`apps/host/Desktop` | Electron 桌面壳、托盘、受限原生桥与签名会话 |
| Launcher | `apps/launcher` | 兼容既有的 GUI 快捷启动路径；新安装的手动入口统一为根目录 `NexusPipeline.exe` |
| Maintenance / Installer / Uninstaller | `apps/maintenance`、`apps/installer`、`apps/uninstaller` | 应用更新切换、安装归属、中断恢复与卸载数据选择 |
| SDK / contracts | `sdk/dotnet`、`sdk/frontend`、`contracts` | 公开插件能力与生成的 wire 定义，供插件独立消费 |
| 工具与测试 | `tooling`、`tests` | 源码冻结、依赖管理、构建打包、验证 runner 与受控测试夹具 |

## 从运行入口定位

| 入口或加载约定 | 首个源码位置 | 后续调用方向 |
|---|---|---|
| Host 命令、worker 与无参数桌面启动 | [Program.cs](../../apps/host/Program.cs) | 进入 `Composition/ApplicationHost.cs`；HTTP、CLI、MCP 共用 `Control` 下的同一套用例 |
| Web 页面与全局 Vue 控件 | [main.ts](../../apps/web/src/main.ts) | `app/App.vue` 组合页面，`app/store.ts` 维护路由与共享会话状态 |
| Electron 主进程与预加载桥 | [main.cjs](../../apps/desktop/main.cjs) | 连接 `preload.cjs`、原生签名会话与托盘生命周期 |
| managed 插件加载 | [InstalledExtensionRuntime.cs](../../src/platform/Extensions/InstalledExtensionRuntime.cs) | 按 manifest 的 `managed.entryType` 反射构造，经 SDK 端口访问 Host |
| 插件浏览器模块加载 | [frontend-loader.ts](../../apps/web/src/extensions/frontend-loader.ts) | 从授权 URL 动态导入 `createFrontend`，生命周期由注册表统一管理 |
| 公共控件与生成协议 | [register-elements.ts](../../apps/web/src/ui/register-elements.ts)、`contracts/schemas` | 自定义元素经浏览器回调工作；生成物按 `tooling/generated_sources.json` 的生成器维护 |

测试按归属分布于 `tests/unit`、`tests/integration/storage`、`tests/windows` 和 `tests/frontend`，SDK 契约测试位于 `tests/contracts`。部分共享源码文件会被多个 `.csproj` 链接编译，删除前必须核对所有编译上下文、序列化格式与动态加载约定。

## 业务事实归属

| 业务事实 | 归属领域 | 主要实现位置 |
|---|---|---|
| 脚本、账号、绑定与队列定义 | Automation | `src/core/Automation`、`src/platform/Automation` |
| 运行受理、调用额度、预算与结果 | Execution | `src/core/Execution`、`src/platform/Execution` |
| 已保存配置修订、调用输入与外部原现场 | Configuration | `src/core/Configuration`、`src/platform/Configuration` |
| 日程 occurrence、分钟水位与等待状态 | Scheduling | `src/platform/Scheduling` |
| 历史记录、日志与截图投影 | Records | `src/platform/Records` |
| 插件安装、激活与 scope | Extensions | `src/platform/Extensions` |
| 秘密、通知、设置与维护事务 | 对应领域 | `src/platform/Security`、`src/platform/Notifications`、`src/platform/Settings`、`src/platform/Maintenance` |

共享存储内核位于 [Storage](../../src/platform/Storage)，包含 SQLite、文件与恢复基础设施。更细粒度的调用边界见[Storage 用例归属](storage-owners.md)。派生缓存与索引仅用于加速读取，业务权威始终归属原领域 owner。

## 核心业务主线

- **执行**：控制入口 → `ExecutionAdmissionService` 冻结输入与准入 → inbox → `AttemptRuntimeSession` → 原生 Job、配置采集与原现场还原 → 原子提交终态与历史投影。详见[执行计划与准入](../reference/execution.md)。
- **配置**：初始来源或已保存修订 → 独立调用输入 → 校验活动输出 → 还原外部原现场 → 按策略决定是否长期发布；同一次运行内的普通重试直接接续有效活动输出。详见[配置生命周期](configuration.md)。
- **启动**：实例与格式准入 → 处理当前恢复候选 → 服务、插件与调度就绪；已完成历史在访问、维护或显式诊断时按需加载。详见[启动、恢复与历史加载](startup.md)。
- **插件**：可信目录与原包 → 安装事务 → scope 激活 → 能力消费 → 撤销并排空。详见[扩展包、安装与实际运行时](../reference/extensions.md)。

八个状态库的写入共用实例单写门与完整事务，配置、执行和通知由各自领域处理跨库关系。恢复前必须核验旧 writer 停止与物理对象身份，未知效果保持隔离；秘密字段统一经专用能力处理。

## 依赖边界与隔离

Host 的 `ExecutionRuntimeServices` 负责组合 `ConfigurationSessionFactory`，由 `StepWriterScope` 提供真实的进程停止事实；配置与执行之间只交换类型化的绑定、成员和现场证据，各自保留事务与恢复归属。编译期依赖边界由 [SourceBoundaries](../../tooling/boundaries/SourceBoundaries.cs) 校验（仅覆盖其声明的规则集合）。

公共 UI 组件只接收窄能力接口和具名动作；SDK 不反向依赖 `apps`，插件仅通过公开 API 访问 Host。Web、CLI 与 MCP 共用同一套业务用例和权限策略，桌面原生动作则另受[桌面原生授权](../reference/desktop-authorization.md)约束。

## 宿主与插件的业务边界

Host 统一消费插件注册的卡片贡献、manifest 元数据、静态图标和模拟器 provider，不在产品代码中按具体插件 ID 分配优先级或硬编码业务逻辑：

| 扩展内容 | 维护归属 | Host 消费方式 |
|---|---|---|
| 概览活动标题、说明、位置与布局键 | 活动插件前端贡献 | `SurfaceContribution.dashboard` 与通用贡献键校验 |
| 专项脚本图标、名称与说明 | 各插件 manifest、图标资源与本地化元数据 | 授权静态图片接口与通用元数据列表 |
| 雷电 14 与 BlueStacks 16 的枚举、目录与命令 | `emulator-support` provider | SDK 描述与证据接口，Host 冻结权限与物理身份 |
| MuMu 驱动及其命令 | Host 内置 Android 能力 | 现有设备、媒体与执行端口 |
| Maa 原生输入与默认预装名单 | Plugins 构建声明与工具 | Host 装配直接消费正式包回执 |
| 专项协议输出与模拟器厂商测试夹具 | Plugins `tests/host-fixtures` | 通过 `NexusPluginFixturesRoot` 显式传入并计入指纹 |

具体机制说明：

- **界面与概览布局**：概览布局持久化通用贡献键；前端准备协调器只负责超时预算、取消与首屏展示，不含任何插件业务逻辑。
- **模拟器 provider**：provider 声明枚举参数、安装提示、配置扩展名、目录规则以及所选实例的目录证据与启停命令；Host 负责校验有界输入、根目录、工具物理身份、安装及授权代次，并将 provider 身份与命令封入执行证据，运行前再由同一 provider 复核当前源。SDK 中的 vendor 为插件声明的有界字符串标识，Host 对目标选择做小写规范与格式校验，在安装身份计算中保留原始拼写，旧配置缺少 provider 身份时仅在存在唯一已发布 provider 时解析并单独保存 owner（不改原配置字段）。
- **预装与编译边界**：预装插件范围由 Plugins 构建声明中的 `bundledByDefault` 决定，经签名本地商店回执传入产品装配，并在首次初始化时从签名目录与一次性选择清单安装，完成后自动清理（Host 不硬编码预装名单）。编译与 AST 边界检查禁止产品代码按固定 `extensionId` 或 `providerId` 分支；契约示例使用独立占位身份，宿主本地化词典不包含插件专属文案。
