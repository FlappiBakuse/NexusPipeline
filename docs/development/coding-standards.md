# 性能优先编码与校验边界规范

本规范定义本仓所有业务代码的最高工程优先级：**以性能为最优先（低配机友好、零干扰游戏与脚本运行）**。校验只允许加在**绝对必要的外部与安全边界**；严禁引入金融/银行级过度防御（多层重复校验、全量加密哈希、高频同步刷盘、常驻短周期轮询、内部全路径 Schema 求值与冗余物理状态机）。

本规范结合本仓全面治理与透明存储重构中实际发现并剔除的过度防御问题制定，作为日常编码、架构评审与代码审查的强制约束。资源预算与实测口径见[性能与有界资源](performance.md)，文件组织见[命名与文件组织](naming.md)。

## 一、核心原则

1. **边界校验一次到位，内部路径默认信任**：在外部输入进入系统的边界完成一次有界、强类型的结构与权限检查，随后将已验证的强类型对象沿内部调用链传递；内部热路径禁止重复解析、重复 Schema 求值或重复往返比对。
2. **优先轻量机制，禁用重型防御替代品**：能用内核对象/完成端口事件等待的，绝不用轮询；能用 `(Length, LastWriteTimeUtc, XxHash64)` 指纹感知变更的，绝不用全量 SHA-256；能用普通缓冲与原子重命名保证一致性的，绝不用逐文件 `WriteThrough`/`Flush(true)`。
3. **不干扰游戏与脚本主负载**：任何在游戏运行、脚本执行、日志采集、窗口捕获或空闲托盘期间持续执行的代码，均不得引入持续 CPU 抖动、碎片磁盘写、大文件全量读盘或大批量文件/目录句柄锁定。
4. **只防真实风险，不为理论极端常态化买单**：区分「真实高频错误 / 不可逆外部副作用」与「极低概率理论篡改」；除下文明确列出的底线边界外，禁止为了防御假设中的并发篡改或极端断电而在普通业务路径叠加多层防护。

## 二、必须保留的 6 条底线边界

轻量化绝不削弱本地游戏管家的核心安全性与真实脚本目录保护能力。以下 6 类边界属于**绝对必要的校验与保护**，必须严格保留：

1. **单实例独占锁与实例身份**：保留 `runtime/instance.lock` 与 `runtime/instance.json`（含 `instanceId`），防止双开踩踏并维持 DPAPI 熵稳定。
2. **Windows Job Object 进程家族管控**：保留 `JobObject`（`KILL_ON_JOB_CLOSE` 与家族进程归零判定），确保停止、取消、超时或 Host 退出时彻底终止脚本及其子孙/Hook 进程，且保留型启动器按整个进程族归零释放资源。
3. **真实脚本目录原配置完整保护协议**：首次修改用户脚本目录前完成原现场备份并在 `nexus.db` 持久落盘 `backup_complete` 标记；区分原文件、原目录、原先缺失三态；确认整组 Job writer 停止后再逐项幂等还原；遇备份不全或第三方外部篡改时保全双份并告警提示，绝不盲目覆盖。
4. **DPAPI 秘密与最小授权边界**：凭据与密钥仅经当前用户 Windows DPAPI 加密存放在 `runtime/secrets/`，熵绑定实例与归属字段；永不明文写入 `runtime/data/`、日志、截图、普通草稿或浏览器存储；明确区分 `keep`、`set`、`clear`。
5. **外部发布包验签与权限身份边界**：更新清单与插件商店目录保留 ECDSA P-256 / SHA-256 验签、渠道与序列防降级、归档摘要及安装回执核对；桌面激活、维护交接与提权判定按用途核验用户 SID 与提权状态。
6. **受控文件原子替换与路径防逃逸**：配置文件修改采用同目录 `.tmp` + 原子替换（跨文件联动配合提交标记）；真实写回、递归清理、图标读取与打开目录接口做轻量根前缀与重解析点校验，拒绝符号链接越界，且绝不直接 `ShellExecute` 执行脚本源码。

## 三、全面治理暴露的过度防御反模式与禁令

以下 10 类问题均来自本仓前期实现中真实存在并已治理清理的银行级过度防御，后续任何功能开发与重构严禁复发：

### 1. 多库跨文件 Super-Journal 与全量同步刷盘
- **历史问题**：写连接 `ATTACH` 8 个 SQLite 库并启用 `journal_mode=PERSIST; synchronous=FULL;`，跨库写入触发 super-journal 多文件原子提交与多次 `FlushFileBuffers`；每次写事务额外执行跨库关系核对与临时触发器；冷启动先为界面主题同步开库校验，再全库重开并对历史执行三轮全量分页对账。
- **编码规范**：
  - 统一使用单库 WAL（`runtime/state/nexus.db`、`synchronous=NORMAL`、`temp_store=MEMORY`、`foreign_keys=ON`），依靠单库外键与索引维持约束。
  - 冷启动桌面呈现直接读取 `runtime/data/config/interface.json` 与 `settings.json`，**禁止前置开 SQLite**；启动恢复只查未终结的活跃行，取消启动期全历史扫描。
  - 仅在即将触发**不可逆外部副作用**的极少数临界写入（如通知标记 `Sending`、改写用户脚本目录前落盘 `backup_complete`）后执行定向 WAL 同步点；普通业务写入禁止强制 `FULL` 或全盘 `fsync`。

### 2. 每次状态跃迁独立物理 Journal 与命名内核互斥量
- **历史问题**：操作每推进一步就新建 `0000000001..N.json` 并 `WriteThrough + Flush(true)`，抢占 Windows 命名内核互斥量、重读全修订链过 Schema 并两次哈希计划文件，导致运行目录堆积数千个碎片文件并引发偶发互斥量拒开。
- **编码规范**：运行期状态、去重事实、备份标记与操作回执统一落入 `nexus.db` 轻量状态表；禁止按状态跃迁新建逐帧物理 journal 文件，禁止用命名内核互斥量串行化常规文件写入。

### 3. 游戏/脚本/截图热路径对 `.exe` 做全量 SHA-256 与长持目录句柄
- **历史问题**：非自身进程核验打开 `.exe` 做全量 SHA-256；启动 PC 游戏前哈希 50~300+ MB 主程序并长持 `.exe` 与全部祖先目录句柄；单次 PC 窗口截图连续 3 次全量哈希目标游戏 `.exe`；判断与截图 broker 启动亦重复哈希自身 `.exe`。
- **编码规范**：
  - 运行期进程与窗口归属核验统一使用内核轻量事实 **`(ProcessId, ProcessCreationTimeUtc, FullImagePath)`**（零磁盘内容读取），按实际安全用途补充 `UserSid` 与 `IsElevated`。
  - **严禁**在脚本运行、游戏启动、窗口截图或判断启动路径上对 `.exe` 做全量内容哈希，严禁为“防替换”长期持有 `.exe` 或其祖先目录句柄。

### 4. 日志与截图走多阶段哈希 Blob 证据链及无差别 `ZeroMemory`
- **历史问题**：运行日志每 64 KiB 或每次流切换就走不可变 blob 存储（SHA-256 + `WriteThrough` + `fsync` + 3 次 `FILE_ID_INFO` + 二次重读校验 + 对普通日志执行 `ZeroMemory`）；截图走 5 阶段 journal/blob；实时预览把全分辨率画面编码 PNG → 解码 → 缩放 → 再编码 PNG。
- **编码规范**：
  - 运行日志直接通过 64 KiB 缓冲顺序追加写入可读 `.log`，辅以极简 `.meta.jsonl` 记录流切换/轮转偏移，运行期在内存中向观察者增量推送，日志尾随采用 `FileSystemWatcher` + 节流 + `ArrayPool<byte>`。
  - 归档截图直接写入 `.png`；实时预览在像素阶段（BGRA）一次缩放后仅编码一次 PNG，并限制在途帧数。
  - `CryptographicOperations.ZeroMemory` 仅允许用于真正的秘密缓冲区（明文凭据、密钥、DPAPI 解密字节），禁止用于普通日志、JSON 或像素缓冲。

### 5. 配置快照多遍全树哈希与逐文件 `WriteThrough`
- **历史问题**：扫描文件树双遍全扫哈希；归档快照 4 遍全读哈希 + 逐文件 `WriteThrough`/`fsync` + 二次校验；写出快照时再逐文件 `WriteThrough` 并重扫 2 遍。
- **编码规范**：账号配置快照直接以可读文件树存于 `runtime/data/profiles/`；外部变更感知采用 `FileSystemWatcher` + `(Length, LastWriteTimeUtc, XxHash64)`；常规文件复制与落盘使用标准缓冲与同目录 `.tmp` 原子替换，禁用逐文件 `WriteThrough` 与多遍重复哈希。

### 6. 内部全路径 JSON Schema 求值与往返 `DeepEquals`
- **历史问题**：在运行时常驻上百份 Draft 2020-12 Schema，内部每次读写都经过逐层 `HashSet` 查重 + SHA-256 缓存键 + `JsonSchema.Evaluate`；每次读取自动化目录先跑 8 条全表 `SUM(length)` 预算检查并对 Hook 做往返 `DeepEquals`。
- **编码规范**：
  - 外部边界（HTTP/MCP 请求体、外部导入包、插件 `extension.json`、商店/更新清单、用户手改 `config/*.json` 首次加载、上游脚本配置首次入库）使用 `System.Text.Json` Source Generator 强类型模型 + 简明字段范围与引用完整性检查，一次解析并复用结果。
  - **严禁**在内部数据库读取、内存对象传递、日志/截图元数据、内部事件或高频列表查询中执行运行时 JSON Schema 求值、`DeepEquals` 往返比对或全表字节求和扫描。

### 7. 只读资源树整树归档复制与千级句柄锁定
- **历史问题**：在启动外部执行引擎前将数百 MB~1 GB 的只读资源树全量扫描、归档、经 IPC 分块搬运、算双遍 SHA-256 并长持数千个文件与目录句柄。
- **编码规范**：普通只读资源树仅校验所选根目录与相对路径集合，交由执行端原地只读加载，仅把可写运行输出放入临时目录；只在加载点核对实际执行的可执行程序或原生 DLL。

### 8. 高频忙等循环与空闲常驻轮询群
- **历史问题**：脚本/Hook 主循环 200ms、配置 writer 20ms、pretask 10ms、保留型启动器 250ms 忙等轮询；模拟器等待期每秒重读目录并全厂商枚举（拉起外部工具）；调度器、重试、通知、SSE、插件清理、配置清理与前端轮播各自挂 250ms~5s 常驻定时器。
- **编码规范**：
  - 进程退出、Job 家族归零、判定完成、取消与超时统一通过内核等待与 Job 完成端口合并为单次异步事件等待，禁止 `Task.Delay` 轮询进程状态。
  - 模拟器启动等待只查询已绑定的单个目标实例，仅在映射变更时局部重发现。
  - 调度、重试、通知、租约与清理统一改用**精确下一到期时刻 + 信号唤醒**（挂载系统休眠唤醒/校时/配置变更信号）；SSE 使用单源变更广播唤醒订阅者；无到期工作时后台必须零空转轮询、零业务写盘。
  - 前端倒计时与轮播按单次剩余时间调度，标签页不可见或隐藏时立即停止定时器。

### 9. 高频只读查询全表扫描、反复扫盘与重复查注册表
- **历史问题**：账号摘要每次刷新对历史表执行 `ROW_NUMBER()` 全表窗口排序；插件状态列表每次请求扫描目录并重读全部 manifest；读取普通宿主设置时反复查询 Windows 注册表开机自启键。
- **编码规范**：高频只读列表与摘要投影必须按目录/安装修订缓存或由带索引的轻量摘要表直接返回；操作系统外部探测（注册表、工具链路径、磁盘枚举）只在明确打开对应页面、变更设置或执行诊断时按需触发。

### 10. 为隔离而滥用中间进程或长期保留闲置渲染进程
- **历史问题**：JS 判断脚本包入独立 `.NET` 子进程、Python 判断脚本经中间 `.NET` broker 拉起；Electron 主窗口隐藏到托盘后无限常驻渲染进程。
- **编码规范**：
  - 受限脚本优先在进程内预编译沙盒执行（如 Jint `Engine.PrepareScript` + 语句/内存/超时硬限）；外部解释器（如 Python）由 Host 直接拉起并纳入 Job 管理，禁止无必要的多层 broker 进程。
  - 仅对确有同步卡死风险的系统调用（如目标窗口无响应时阻塞的 `PrintWindow`）保留轻量、可强杀的隔离 worker。
  - 桌面端真正隐藏至托盘后按固定策略自动销毁隐藏的 `BrowserWindow` 释放渲染内存，唤回时按单源重建并确保 native session、SSE 与插件挂载严格唯一。

## 四、新增校验前的四问自检清单

在业务代码或 PR 中准备新增任何校验、哈希、锁、刷盘、重试保护或后台定时检查前，必须依次回答以下四问；只要前两问不成立，就**不得**加入该防御逻辑：

1. **这是外部不可信边界，还是内部受控路径？** 内部受控路径（已入库数据、已校验内存对象、同进程模块调用）禁止重复校验。
2. **它防的是真实高频故障或不可逆外部副作用，还是极低概率的理论攻击/异常？** 除六条底线边界外，禁止为理论极端场景引入常态化运行开销。
3. **是否已有更轻量的原生机制替代？** 优先顺序：内核事件 / 完成端口 > 修订号与内存缓存 > `(Length, Mtime, XxHash64)` > 常规缓冲 + 原子重命名 > 有界强类型解析；仅在跨信任边界验签或加密需求时使用密码学哈希。
4. **它是否会在游戏或脚本运行期间、或软件空闲托盘期间产生持续 CPU / I/O / 内存 / 句柄开销？** 若会，必须重新设计为事件驱动、按需触发或彻底移除。

## 五、校验边界速查表

| 场景 | 准许做法（性能优先） | 明确禁止（过度防御） |
|---|---|---|
| HTTP / MCP / 外部导入 / 手改 `config/*.json` | 边界一次强类型反序列化 + 范围与引用完整性检查 | 内部每次读写跑 JSON Schema 求值或 `DeepEquals` |
| 进程 / 窗口 / 截图归属核验 | `(PID, ProcessCreationTimeUtc, FullImagePath)`，按需加 `UserSid`/`IsElevated` | 运行期对 `.exe` 算 SHA-256、锁祖先目录句柄 |
| 配置与文件变更感知 | `FileSystemWatcher` + `(Length, LastWriteTimeUtc, XxHash64)` | 双遍/四遍全树 SHA-256 扫描、轮询重读全文 |
| 常规配置与数据落盘 | 常规缓冲写同目录 `.tmp` + `File.Move(overwrite: true)` | 逐文件 `WriteThrough`、`Flush(true)`、独立物理 journal |
| 不可逆外部副作用临界写 | 单库 WAL 提交后定向同步点 + 幂等去重键 | 全库常驻 `synchronous=FULL` 与跨库 super-journal |
| 运行日志与截图 | 64 KiB 缓冲顺序追加 `.log` + `.meta.jsonl`；直写 `.png`；BGRA 一次缩放编码 | 64 KiB 切片哈希 blob、5 阶段截图证据链、对日志 `ZeroMemory` |
| 进程等待 / 调度 / SSE / 清理 | Job 完成端口、精确下一到期时刻、单源事件广播 | 10ms~1s 忙等轮询、每秒全厂商枚举、空闲常驻定时器 |
| 高频只读状态查询 | 按修订缓存投影、带索引摘要表、按需查注册表 | 每次请求全表窗口排序、逐目录重扫 manifest、高频读注册表 |

## 六、自动化 Lint 规则映射与 LLM 时代工程原则

运行 `python -B tooling/nexus.py check --scope lint` 检查文本、Python 语法与下列性能规则。其余编码规范由代码审查把关。

| Lint Rule ID | 检测目标 | 替代方案 |
|---|---|---|
| `DEF_NO_BANNED_ARCHETYPES` | 文件名命中已禁用的防御性结构或生成物。 | 删除冗余结构，复用 ConfigurationDocument 或 DatabaseConnections。 |
| `DEF_NO_VERIFY_TREE_RESCAN` | 写入路径调用 VerifyTree 重新扫描资源树。 | 复用事务开始时捕获的配置快照及文件元数据。 |
| `DEF_FILE_LINE_BUDGET` | 手写文件超过 800 个物理行。 | 沿现有业务职责拆分源码，保持入口和资源生命周期清晰。 |
| `DEF_NO_RUNTIME_JSON_SCHEMA` | 命中运行期 JSON Schema 校验或依赖声明错误。 | 使用 BoundedJson、StrictJson 或 DTO 的显式字段校验。 |
| `DEF_NO_ROUNDTRIP_DEEP_EQUALS` | 将 JsonSerializer.Serialize 用于往返判等。 | 直接比较类型化字段，或对已有 JsonNode 使用 JsonNode.DeepEquals。 |
| `DEF_SQLITE_TABLE_LOCK` | CREATE TABLE 超出已登记的 SQLite 表归属或额度。 | 复用 NexusStateSchema.sql 中现有表及 DatabaseConnections 事务。 |
| `DEF_NO_SQLITE_HOT_CHECK` | 在数据库检查入口以外运行全库 PRAGMA 检查。 | 通过 DatabaseInspection 执行维护检查，业务路径查询所需记录。 |
| `DEF_NO_OS_HANDLE_SPREAD` | 原生句柄 API 或物理身份逸出底层资源所有者。 | 通过现有文件、流或 Storage/Files 的所有者接口访问资源。 |
| `LLM_NO_SILENT_CATCH` | 空 catch 吞掉未限定的异常。 | 捕获具体可恢复异常，或将错误交给现有失败处理（如控制面 ControlErrors）。 |
| `PERF_SHA256_HOT_PATH_GUARD` | 变更检测热路径调用 SHA256。 | 使用 ConfigFingerprint 或 XxHash64 进行非安全用途的变更检测。 |
| `PERF_NO_BUSY_POLLING` | Thread.Sleep 阻塞线程等待。 | 等待现有完成信号，或使用可取消的 Task.Delay。 |
| `PERF_NO_WRITETHROUGH_OR_FSYNC` | WriteThrough、Flush(true) 或 FlushFileBuffers 强制落盘。 | 使用普通缓冲写入，或复用 DatabaseConnections 的现有持久化事务。 |
| `PERF_NO_FRONTEND_POLLING` | setInterval 引入固定间隔前端轮询。 | 订阅 ControlEventFeed 提供的事件流，按修订刷新对应视图。 |
| `PERF_NO_NAMED_MUTEX` | 创建 Mutex 超出安装器的进程互斥边界。 | 复用进程内同步原语，安装器复用 InstallerRuntimeGate。 |
| `PERF_NO_SQLITE_UNSAFE_PRAGMA` | PRAGMA 关闭同步保障或使用易失日志模式。 | 复用 DatabaseConnections 配置的连接和事务。 |
| `DEF_LINT_ALLOW_LOCK` | lint-allow 规则、路径、事由、绑定或额度超出授权。 | 按触发规则的替代方案改写，并移除对应无效标记。 |
| `TEXT_FORMAT` | 源码文本格式无效。 | 使用无 BOM 的 UTF-8 和 LF 保存文件，移除 NUL 并补齐文件末尾 LF。 |
| `PYTHON_SYNTAX` | Python 源码语法无效。 | 按仓库支持的 Python 语法修复报错语句及其上下文。 |
| `PERF_NO_GC_COLLECT` | 显式触发 GC 或阻塞等待终结器。 | 使用 using 或 await using 确定性释放资源，热路径复用 ArrayPool<byte>。 |
| `LLM_NO_UNFINISHED_STUB` | 生产路径主动抛出 NotImplementedException。 | 完成领域用例，按现有结果契约返回明确的失败状态。 |
| `SEC_NO_BROWSER_SECRET_STORAGE` | 浏览器存储访问了明确的敏感字面键。 | 通过 Host 的 SecretFieldService 处理凭据，前端只接收 SecretStatus。 |
| `ARCH_PLUGINS_SDK_ONLY` | 插件依赖了公开 SDK 及仓内共享模块以外的源码。 | C# 使用 NexusPipeline.Extensibility，前端使用 @nexuspipeline/extension-sdk 或仓内 frontend-ui。 |
| `PERF_NO_SYNC_OVER_ASYNC` | 同步阻塞等待异步任务完成。 | 沿调用链传递 async/await 与 CancellationToken，或向现有异步队列派发。 |
| `PERF_NO_NONSECRET_ZEROMEMORY` | 在已登记的安全或凭据清理边界以外调用 CryptographicOperations.ZeroMemory。 | 普通缓冲区复用 ArrayPool<byte> 或正常回收，凭据交给 SecretFieldService 等秘密所有者。 |

`tooling/frontend_theme.mjs` 的 `FE_NO_RAW_COLOR` 检查业务 Vue 和 CSS 样式中的十六进制与颜色函数字面量。主题定义集中在 `apps/web/src/styles/theme.css`，业务样式使用 `var(--nx-*)` 语义令牌。已核准的纯白前景、遮罩、阴影及既有基线声明使用精确例外。

`STRUCT_MAX_NESTING` 由代码审查判断实际控制流，大括号词法计数不参与拦截。

| 原则或性能反模式 | 人工审查 | 核对项 |
|---|---|---|
| 热路径重复哈希与缓冲区清零 | 人工审查 | 核对可信来源、缓存失效条件和秘密所有权。 |
| 内部 Schema 求值与 JSON 往返自比 | 人工审查 | 核对外部输入边界与比较操作的业务语义。 |
| 忙等与前端固定轮询 | `PERF_NO_BUSY_POLLING`、`PERF_NO_FRONTEND_POLLING` | 检查事件驱动、空闲唤醒与取消。 |
| 资源树复制与闲置中间进程 | 人工审查 | 核对复制量、句柄数、进程生命周期和隔离收益。 |
| 内部 XML 文档注释 | 人工审查 | 将领域说明放在规则所有者处。 |
| 线性优于嵌套 | 人工审查 | 控制流最多 4 层，线性 `else if` 链计 1 层。函数超过 200 行，或超过 100 行且嵌套超过 4 层时审查拆分。 |
| 内聚优于拆分 | 人工审查 | 生产源码最多 800 个物理行。核对不足 40 个有效行的文件是否具备独立边界，并检查末级目录的共改关系。 |
| 代码优于注释 | 人工审查 | 用命名表达职责，保留资源归属和事务时序等边界说明。 |
| Lint 优于约定 | 人工审查 | 核对豁免的适用位置、原因和架构边界。 |
| 暴露优于隐藏 | 人工审查 | 显式传递行为参数，处理具名异常，核对公开导出。 |
| 实测优于 Mock | 人工审查 | 用真实依赖和临时目录断言可观察行为，按同一行为场景组织测试。 |

### 被拦截后标准处理三步法

1. 阅读诊断中的「原因」「禁止绕过」「替代方案」「复验命令」，定位触发条件。
2. 按替代方案改写，执行诊断给出的复验命令。
3. 确需例外或调整上限时立即停工，向用户说明触发条件、影响和必要性，取得明确授权后才可调整。严禁私加 `lint-allow` 或修改策略绕过检查。
