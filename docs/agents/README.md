# Agent 任务地图

建议按以下顺序查阅资料：[根指令](../../AGENTS.md) → 下表对应行 → 领域文档 → 生产代码 owner、直接调用方及相关测试。通用开发流程见 [CONTRIBUTING](../../CONTRIBUTING.md)，验证命令见[验证规范](../development/validation.md)。无需一次性通读全部 `docs/`。

| 任务范围 | 首读文档 | 代码起点 | 验证重点 |
|---|---|---|---|
| 定义、账号、绑定与队列 | [自动化](../reference/automation.md) | `src/core/Automation`、`src/platform/Automation`、`apps/host/Control/Automation` | 顺序、修订、引用关系与真实控制入口 |
| 首次快照、进度、同步与编辑 | [配置](../architecture/configuration.md)、[配置存储](../reference/configuration-storage.md) | `src/platform/Configuration`、`src/platform/Execution/Admission/ExecutionAdmissionPort.cs` | 首次建立、重试接续、CAS 与原现场恢复 |
| 普通失败、冷恢复与预算 | [状态与重试](../architecture/state-and-retry.md) | `src/core/Execution`、`src/platform/Execution` | 所改结果分类与一条实际消费链 |
| 数据库、备份与回收 | [存储](../reference/storage.md) | `src/platform/Storage/Sqlite`、`RuntimeLayout` | 单库原子提交、身份校验、完整备份与引用保护 |
| 日程、通知与完成动作 | [调度](../reference/scheduling.md) | `src/platform/Scheduling`、`src/platform/Notifications` | occurrence 去重、Unknown 只读核对与授权效果 |
| HTTP、CLI 与 MCP | [控制面](../reference/control-http.md) | [Program.cs](../../apps/host/Program.cs)、[ApplicationHost.cs](../../apps/host/Composition/ApplicationHost.cs)、[ControlCapabilityPolicy.cs](../../src/core/Control/ControlCapabilityPolicy.cs) | 共享用例、权限策略、错误码与 operation 身份 |
| 页面、草稿与即时设置 | [前端](../architecture/frontend.md)、[Web 状态](../reference/frontend-state.md) | `apps/web/src/app`、`pages`、`control`、`components` | 真实表单、原操作结算、可见性与资源释放 |
| 公共控件与插件 UI | [组件复用与布局检查](../architecture/frontend.md#组件复用与布局检查)、[前端 ABI](../reference/frontend-abi.md)、[扩展前端](../reference/extension-frontend.md) | `apps/web/src/ui`、`sdk/frontend` | AST/类型边界与实际插件调用方 |
| GUI、托盘、退出与重启 | [桌面启动](../architecture/desktop-startup.md)、[桌面授权](../reference/desktop-authorization.md) | `apps/host/Desktop`、`apps/desktop` | 同源原生入口、失败处理与超时释放 |
| 安装、更新与卸载 | [维护](../operations/installation.md) | `apps/installer`、`apps/maintenance`、`apps/uninstaller` | 受影响的实际成品事务 |
| 插件目录与激活 | [扩展](../reference/extensions.md) | `src/platform/Extensions` | 初始化、撤销、离线恢复与目录变更 |
| SDK 与项目编译 | [SDK](../reference/sdk.md)、[编译](../reference/compilation.md) | `contracts`、`sdk`、Host producer → Plugins import | 生成一致性、独立消费者编译与必要运行边界 |
| 性能与读写归因 | [性能](../development/performance.md)、[编码规范](../development/coding-standards.md)、[诊断](../operations/diagnostics.md) | 实际热点所属 owner | 同源输入、绝对读写、CPU/内存与回退对比 |
| 文档维护 | [文档导航](../README.md) | 对应主题的唯一维护位置 | 链接、锚点、源码路径、命令与当前状态 |

测试代码分布在 `tests/unit`、`tests/integration`、`tests/frontend`、`tests/windows` 和 `tests/tooling`，具体筛选范围以各 runner 实际支持的能力为准。

职责分工上，Host 维护公共契约与权限边界，Plugins 维护上游参数、任务与日志语义。仅在公共契约变化或直接消费方受影响时才扩大跨仓验证范围。同源 SDK 须使用真实生成器回执；固定上游规则以 Plugins 对应项目页和上游锁文件为准。
