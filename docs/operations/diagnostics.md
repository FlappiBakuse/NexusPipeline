# 诊断与支持材料

`GET /control/v1/doctor`、CLI `control doctor` 与设置中的「系统诊断」页共用同一个 Runtime 用例及 `control.doctor.read` 权限。诊断按需只读触发，不参与日常轮询，也不会执行任何脚本、解释器、ADB 命令或网络探测。检查状态区分为 `pass`、`warn`、`fail`、`notRequired` 与 `notRun`；仅确认文件存在并不证明依赖可执行或设备可用。

## 诊断检查项

| 检查项 | 事实归属与检查口径 |
|---|---|
| `host.version` | 当前 Host 0.18.0、SDK 0.1.0，同时记录实际运行框架、操作系统与架构 |
| `host.admin-integrity` | 当前 Windows 令牌的管理员权限状态：正式版与完整验收版要求管理员权限，普通测试构建可在普通权限下运行 |
| `host.install-write` | 检查当前实际载荷根目录：独占创建随机命名探针文件，写入、刷盘并删除；失败时不声称可更新 |
| `web.listener` / `mcp.listener` | 已启动 Host 实际绑定的监听端口；MCP 未启用时为 `notRequired` |
| `recovery.state` | 当前 `RecoveryIndex` 的准入状态、修订号、隔离数与持有计数，不导出资源名或原因原文 |
| `update.transaction` | 持久维护操作计数及自动更新循环健康度，待处理或异常时需关注 |
| `config.recovery` | 当前未完成配置编辑会话数；具体恢复仍由配置事务与 `RecoveryIndex` 负责 |
| `execution.state` | 当前执行消费者健康度及待确认操作计数 |
| `scheduler.state` | 调度循环健康度、已定义队列数及等待触发的 occurrence 计数 |
| `plugin.runtime` | 已安装插件的身份、版本、期望启用状态与当前活动状态；运行状态不明时为 `notRun` |
| `plugin.pending` | 未完成的插件 apply journal 计数，不绕过原插件恢复流程 |
| `dependency.python` | 存在 Python 判定脚本时，核对当前 discovery 在 `PATH` 中找到的解释器文件，不实际执行 |
| `dependency.adb` | 存在 Android 目标时，核对所选根目录下的 ADB 与截图工具文件，不以全局 `PATH` 替代显式工具，也不连接设备 |
| `logs.recent` | 最多 64 条类型化完成事实；尚无完成记录时为 `notRequired` |

旧版诊断中的管理员状态、安装目录、Web/MCP、更新与配置恢复、执行与调度、插件与待处理操作、Python/ADB、日志及版本信息均已映射至上表。未知 writer 与外部副作用继续由原业务 owner 保留、隔离和恢复，诊断接口不做任何修复或重放。

## 支持包导出

支持包共用 `control.doctor.read` 权限，通过 `GET /control/v1/support` 返回不超过 65,536 字节的 ZIP 压缩包，且不在运行目录落盘保存。包内固定包含 6 个文件：`manifest.json`、`doctor.json`、`environment.json`、`plugins.json`、`runtime-state.json` 与 `safe-log.json`。

内容严格限定在白名单内：基础环境信息、插件身份/版本/活动布尔值、状态计数及类型化完成事件。绝不读取或导出配置正文、凭据、Cookie、截图、数据库原字节、worker 原文、私有原因、任务或账号名称以及本机路径。环境版本与插件文件存在检查同样不替代真实运行资格。

CLI 调用示例：

```text
NexusPipeline.exe control doctor --address http://127.0.0.1:58731
NexusPipeline.exe control support --address http://127.0.0.1:58731 --binary-stdout true
```

支持包的 `stdout` 为二进制流，非交互 CLI 的诊断消息仍输出至 `stderr`；调用方须自行重定向至安全的外部文件路径。

## 启动与读写归因

排查重复 I/O 时，先绑定当前源码清单，再将文件、SQL、网络、流输出与内存操作分类记录。每条候选须给出资源表达式、调用者、启动或周期触发链、循环结构及变化门禁；不同的 SQL 语句与互斥分支保留各自语义，静态未解析的调用保持待审查，实际成本以独立的启动、更新和稳定闲时采样为准。插件目录按活动载荷、签名 ZIP、旧事务工作树和业务数据归属分别统计，相同摘要不能直接作为删除授权。

启动分段计时规则：

- `startup.profile` 汇总数据库准入、恢复与逐插件激活；阶段墙钟时间以 `startup.stage` 为准，并发及嵌套子项不可简单相加。
- `provider.prepare` / `inputs` / `runtime.capture` / `runtime.protect` / `hold` 区分输入准备、闭包与重新保护；`managed.load` / `metadata` / `callback` 区分加载、PE 扫描与激活回调。
- `inventory.*`、`history.protect` / `sql-snapshot`、`extension.binding` / `binding-sql`、`contract.evaluate`、`writer.executor` / `identity`、`recovery.*`、`execution.reconcile`、`providers.restore` 分别指向各自生产 owner；连接打开计时不代表全部 SQL 开销。
- `installation.sql.validate`、`activation.sql.validate`、`catalog.sql.validate` 与 `history.text.parse` 分别记录实际完整核验或解析次数。
- 浏览器端通过 `nexus.frontend.<extensionId>.<stage>` 记录 `resources`、`import`、`identity-before`、`activate`、`identity-after` 各阶段耗时（同阶段保留最近一次，失败或取消仍保留耗时，不记录账号、请求内容或秘密），结合 session / 当前页 / 插件准备、界面展示与网络时间线即可定位首屏阻塞。

逐文件与进程族归因规则：

- 从首次创建进程前开始采集，记录管理员令牌、动态后代创建身份、事件丢失与解析缺口；保留进程句柄并核对内核创建时间，确认子进程出生晚于当前父进程，防止父 PID 复用混入无关进程。
- ETW 按进程创建/结束事件、内核身份与存活区间归因，并与资源采样成员交叉核对；System 进程对 runtime 的已解析回写单独列出。
- 设备事件发生丢失的窗口标记为缺测，保留观察值与丢失计数；独立完整的 CPU、内存与进程逻辑 I/O 按各自范围报告。
- 按原始历史 run、journal 与资产路径精确匹配读写，避免只按目录汇总归因；当前 SQLite 与旧历史正文分列，系统映像加载、IPC 与业务校验结合真实调用栈解释。
- SQL 归因记录真实语句与查询计划，区分索引查找、标量子查询与表扫描；观察器自身开销与常规复测分开统计。
- 控制请求的 I/O 失败日志仅记录异常类型与 owner 方法名，不输出请求正文、秘密或任意异常消息。

## 逐库事务与队列归因

SQLite 文件 I/O 按 `state/nexus.db`、WAL 与共享内存文件归因。事务耗时和 busy 等待归于实例。文件采样区分 SQL、运行日志、配置、物理 journal、blob 及进程管道。常规运行以汇总指标记录 SQL 活动。

队列阶段将 Host、桌面与插件管理开销同脚本、游戏进程开销分开统计；墙钟、累计 CPU、嵌套计时、等待与读写窗口各保口径，重叠阶段不相加。HTML 报告关联逐库 SQL、文件读写与未知归属，并明确标示设备事件丢失。

完整数据库检查返回 WAL 状态库的实例身份、契约与长度，在线备份回执记录单库文件及摘要。排查耗时须提供 CPU 热点与端到端观测数据。

## 宿主运行日志

宿主日志逐条读取当前生效的日志级别，输出至 `stderr` 并追加到 `runtime/data/logs/host/host-YYYY-MM-DD.log`。修改设置后立即影响后续日志过滤。ASP.NET Core 日志最低级别固定为 `Warning`。

维护诊断追加到同目录的 `maintenance-YYYY-MM-DD.log`。运行诊断追加到所属运行目录的 `diagnostics.jsonl`。归档目录使用运行开始时的本地日期，终结摘要 `run.json` 记录全部已提交 attempt 及结束日。数据库恢复时，Host 从终结摘要恢复运行、步骤、最近绑定结果和成功计数索引。
