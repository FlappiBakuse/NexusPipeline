# Storage 用例归属

各领域的编排与持久化 owner 位于 `src/platform/<Domain>`。Host Control 处理传输协议、当前权限与入口参数，Core 维护纯领域规则。共享 SQLite、文件和恢复基础设施位于 [Storage](../../src/platform/Storage)。Roslyn 源码守卫 `STORAGE_NO_UPWARD_DEPENDENCY` 阻止该目录引用上层业务命名空间。

| 控制面用例入口 | 流程 owner | Core 纯规则 | SQL 与文件介质 | 恢复与副作用边界 |
|---|---|---|---|---|
| `AutomationUseCases` | `AutomationDefinitionService` | `AutomationEdits`、`AutomationCatalogPolicy` | `AutomationDefinitionStore`、`AutomationRows` | 单次 SQL 事务，不启动脚本 |
| `ExchangeUseCases` | `AutomationImportService`、`AutomationExportService` | 资产准备与定义规则 | WAL 资产计划、`data/attachments` | 持久受理后按资产准备规则发布 |
| `ExecutionUseCases` | `ExecutionControlService`、`ExecutionAdmissionService`、`ExecutionPlanBuilder` | `ExecutionSelectionPolicy`、准入规则 | 来源行、冻结计划、`runAttempt` journal | 受理后计划冻结，资源租约约束副作用 |
| `ExecutionQueueService`、`ExecutionRunner` | `AttemptRuntimeSession`、`ExecutionRuntimeStep` | `RetryDecision`、执行与判定规则 | `ExecutionAttemptProjection`、writer 与结果行 | 队列集中维护调度、活动投影与修订通知，执行器确认 Job 停止并收齐输出后还原配置 |
| `CompletionActionService` | `CompletionIntentSource`、`ExecutionRunFinality` | 完成动作策略 | 完成 intent 与回执 | 本机授权、排空、原生调用与宿主退出分步核验 |
| `ConfigurationValueUseCases` | `ConfigurationValueService`、`NativeConfigEditorSession`、`RunCompletionService` | 配置补丁、同步与恢复规则 | 配置修订、交换计划 | 核验 writer 停止与物理身份；业务成功不替代恢复证明 |
| Host 日程生命周期 | `ScheduleRuntimeService`、`PersistentScheduleService` | `ScheduleMinutePolicy`、`StartupQueuePolicy` | occurrence、水位与已受理来源 | 未受理等待项可重验，已受理计划冻结 |
| `RecordUseCases` | `RunRetentionService` | 运行留存规则 | `RunRecordStore`、`run.json`、直接媒体文件 | 先发布退役事实，再删除已结算运行的媒体 |
| `NotificationUseCases` | `NotificationCatalogService`、`NotificationDeliveryService` | `NotificationRoutingPolicy` | 通知任务、投递 intent 与回执 | 网络结果未知时禁止自动重放 |
| `ExtensionUseCases` | `ExtensionPackageService`、`ExtensionApplyCoordinator`、`InstalledActivationService` | 扩展适用性与更新规则 | 已安装修订、候选与发布计划 | 使用期引用、激活门禁与载荷恢复各自独立 |
| `SettingsUseCases` 与秘密端点 | `HostSettingsService`、`SecretFieldService`、`ControlTokenService` | `HostSettingsPolicy`、秘密 `keep`/`set`/`clear` | 设置修订、密文与秘密准备记录 | 普通 DTO 禁止明文，秘密发布与撤销独立核验 |
| `HostMaintenanceController` | `HostUpdateService`、`MaintenancePendingStore` | `AutomaticUpdatePolicy` | 可信 feed、维护操作与 payload journal | 排空、跨进程交接与候选载荷校验 |
| `RuntimeStorageControl` | `RuntimeConfigStore`、`StorageAdmission`、`LocalExplorer` | 本机控制来源与资源归属 | `data/config`、运行媒体目录与 WAL 状态库 | 外部修复检查、数据库恢复确认和受控资源定位 |

## 共享基础设施与主调用链

`RuntimePayloadReclamation` 在独占启动恢复窗口内遍历业务表引用和冻结载荷的引用闭包，回收零引用行。业务 owner 各自持有并发布其计划与证据，回收在业务生产者开始前结束。

Platform 组合入口注册运行库和实例租约钩子。新库在建库事务内初始化设置和凭据身份。写事务经配置快照、运行配置与秘密绑定的同步回调提交 SQLite，随后发布扩展资产和变更信号。提交失败时，配置快照和扩展资产按原顺序清理。维护域的启动编排构造各域的恢复 handler，由通用恢复协调器执行。

`NexusStateDatabase` 单写门、`InstanceLease`、`ResourceLeaseManager` 与 `RecoveryIndex` 提供全局并发与安全基础设施，但不充当第二套业务状态权威。普通启动由 `StateDatabase.OpenCurrent` 与 `StartupJournalRecovery` 负责身份、格式与当前恢复候选核验；显式完整诊断则经 `JournalStartupAdmission` 在单次核验作用域内复用同一只读 `NexusStateDatabase` 检查全部历史库存与停止证明（当前 schema 为唯一准入，旧版或未知原字节只读拒绝）。各 journal 类型的 typed owner 各自维护计划与物理证据，未知副作用一律不自动重放。

主要调用链说明：

- **执行与终态**：执行 writer 与取消入口直接调用 `ExecutionAttemptProjection` 并传入当前 `ContractReader`；`ExecutionRunFinality` 由 Platform 完成动作消费者直接使用，Core 保留纯决策数据及存在实际消费者的终态 observer 边界。配置解析、通知路由、插件使用期与实例租约均为实际运行中的独立边界。
- **队列与完成主线**：`AutomationUseCases` / `ExchangeUseCases` 校验敏感动作权限 → `ExecutionAdmission` 冻结输入 → `BindingSkipStore` 调用 Core `RetryDecision` 分类 → `CompletionIntentSource` 汇总完成候选 → `LocalCompletionAuthorization` 核验真实本机来源 → `CompletionActionStore` / `Effects` 持久化倒计时与执行效果。
- `ConfigurationValueUseCases` 解析配置补丁并检查调用权限。`ConfigurationValueService` 校验快照修订。`ProfileSnapshotService` 在共享资源准入下发布配置文件和操作结果。
- **调度主线**：`ScheduleRuntimeService` → `ScheduleOccurrenceStore`（内部调用 `ScheduleMinutePolicy`）→ 等待准入；单个日程遇到未知时区时只记录该日程诊断，不影响其他日程。

## 运行配置绑定证据

配置准入、进度同步、运行收尾、重试接续与冷恢复共用类型化的运行绑定证据。职责拆分如下：Execution 读取父 attempt、冻结执行计划与具体调用，提供账号、步骤、writer 命令、调用计划引用与重试来源校验；Configuration 基于这些事实核对自身资源成员、journal 登记、修订、摘要与现场，继续负责进度、还原与发布。快照收尾由 Execution 校验并向父 journal 追加 intent，再由 Configuration 核验配置会话与已还原现场。

上述读取与复核覆盖普通调用、已核验父计划的重试读取及冷启动预检，全程在现有事务、实例租约与资源拥有期内执行，沿用既有 writer 停止证明、持久格式与公开协议。

| 边界 | 当前行为 |
|---|---|
| 依赖边界 | 配置绑定、收尾与恢复入口仅消费类型化执行事实与操作；Roslyn 边界检查拦截对执行私有编解码器的引用 |
| 正常收尾 | 原配置进度、原现场与终态回执保持准确；writer 未核验停止、成员或摘要错绑时拒绝发布 |
| 重试接续 | 同一次运行的下一调用读取上一轮已封存进度，新 attempt 沿用已登记来源；篡改调用归属时拒绝接续 |
| 冷恢复 | 只读启动预检核验完整绑定；中断的 intent 由既有恢复 owner 按原操作 ID 与同一发布边界接续 |

### 配置收尾成员清单

Execution 基于已核验父 journal 及各调用的步骤、冻结配置计划引用发起收尾资格核对。Configuration 在当前只读事务内核验会话、主体与资源操作，再检查冻结计划覆盖完整性、登记状态与子 writer 停止证明，返回已核验会话。父效果门、父 writer 停止、未进入执行时的现场租约、已执行时的采集证明及末次登记表修订核对继续归 Execution 负责。

| 边界 | 当前行为 |
|---|---|
| 依赖边界 | Roslyn 拦截执行收尾入口直接引用 Configuration 私有编解码器与会话行实现，仅放行类型化配置清单核验 |
| 收尾成员 | 合法的已登记、已安装与已还原成员进入正常收尾；外来主体、错误计划、缺失成员、隔离子项或未确认停止的 writer 均被拒绝 |
| 恢复与重试 | 已识别的原收尾意图按原操作 ID 续做；损坏证据在只读预检中拒绝并保留原字节，已完成回执继续支持重放 |

### 后继准入、重试和终态的配置现场

Execution 从已核验调用历史提供步骤、冻结配置计划引用、调用序号与未派发判定；Configuration 在调用方原有的 SQLite 事务内核验还原登记与组完成状态，并通过同一现场证据 owner 持有物理只读租约。已登记子项沿用 journal、现场恢复与 writer 停止核验；允许未登记的子项也须证明对应调用不存在配置会话、journal 与工作区，且原目标仍匹配冻结快照。后继准入、重试追加与终态提交均在原有作用域内持续持有租约。

| 边界 | 当前行为 |
|---|---|
| 依赖边界 | 现场持有与登记核验统一经由 Configuration 类型化入口，Roslyn 拦截执行侧两处入口回退引用私有实现 |
| 后继与重试 | 即使现场已还原，前置组未提交时仍拒绝准入，提交后放行；普通重试接续已封存进度并最终还原原目标 |
| 未派发与终态 | 真实取消、预算耗尽与冷恢复按既有证据处理未派发步骤；仅在核验登记与现场后才发布终态，回执写入失败按原事务回滚 |

## 调度来源与通知队列证据

Scheduling 核验定时与手动调用的来源、开始记录、执行预算、允许运行的通知任务与当前回调权限。通知提交经调度提供的绑定借用原运行资源，并在原提交事务内复核调用仍处于开放状态；持久来源读取提供已核验的操作、运行与开始证据，供投递、回读与恢复复用（包含已结束的来源调用）。

Notifications 构造提交入口，负责通知目录、目标与凭据快照、投递成员、待投递索引与队列活动。入队在同一事务内原子发布来源与全部投递成员，提交后再以同一已核验来源校对运行身份与成员完整性。调度与通知共用中立的 SQLite 命令构造与持久计划格式规则，保持现有持久字节、资源租约、队列代次与回执协议不变。

| 边界 | 当前行为 |
|---|---|
| 依赖边界 | 通知入口与回读仅消费调度绑定与类型化证据，调度侧通过自身 owner 与中立持久化规则读取；Roslyn 双向拦截私有实现引用 |
| 队列触发 | 定时与启动队列按原身份触发；等待中队列重验来源，已受理调用保持冻结，重复扫描与重启沿用原有去重规则 |
| 通知投递 | 定时与手动通知按原目标发布；篡改来源、失效回调或不完整扇出直接拒绝，扇出失败整体回滚，提交后的队列活动保留至工作结清 |
| 重试与去重 | 相同请求返回原受理结果，冲突请求拒绝；发布失败沿原来源接续，已确认发送的回执不重复投递，网络结果未知保持未知 |
