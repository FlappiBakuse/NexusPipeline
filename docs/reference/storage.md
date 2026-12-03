# SQLite 状态存储

`Platform.Storage.Sqlite` 负责 SQL 语句与数据库连接管理，Core 用例通过类型化端口提交领域事实。`StateDatabase` 是实例级的八库集合与写事务入口，新实例在 `runtime/state` 下创建八个职责独立的数据库文件：

| 文件 | 业务归属 |
|---|---|
| `automation.db` | 账号、脚本、绑定、队列、日程定义、导入与自动化资产 |
| `configuration.db` | 配置修订、编辑会话、运行配置组、进度与同步 |
| `runtime.db` | 幂等操作、journal、writer/Job、资源、effects、恢复容量、调度状态、重试与完成动作 |
| `records.db` | attempt 回执、全局与账号历史、日志/图片目录、资产关系与内容退役 |
| `notifications.db` | 通知目录、来源、路由、投递记录与回执 |
| `extensions.db` | 插件安装、版本、激活、扩展文档与图片元数据 |
| `system.db` | 宿主设置、开机自启、秘密引用、更新信任与维护事务 |
| `content.db` | 共享不可变 blob 登记（原始字节由内容存储独立管理） |

每个库写入 `nexus.state.domain` v1、领域名、实例 ID 与本库 SQL 契约摘要，集合摘要绑定全部八库契约。SQL 均显式限定领域（`main` 为 `runtime.db`，其余别名与文件名前缀一致）：只读连接按需挂接业务库；写连接通过 `ATTACH` 挂接完整八库，启用 `PERSIST` 回滚日志、`FULL` 同步、库内外键与有限 busy 等待，经由实例单写门串行化（上限 64 个活跃/等待请求，等待上限 2 秒），跨文件原子提交依赖 SQLite 回滚与 super-journal（见 [SQLite 原子提交](https://www.sqlite.org/atomiccommit.html)）。

跨库关系由提交入口在事务内批量核对本次变更的子行与删除家族（跨库父键不可变，跨领域级联删除由业务 owner 在同一事务显式完成，冲突即整体回滚）。数据库初始化仅接受已确认的新空实例，guard 先落盘、八库提交后闭合；缺库、跨实例混用、未知格式、初始化中断或遇到旧单文件 `nexus.db`（提示使用新目录安装）一律拒绝打开并保留原文件字节，严禁补建空库。

## 启动与恢复准入

- **普通启动 vs 完整诊断**：普通启动调用 `StateDatabase.OpenCurrent`，在实例租约内核验 guard、实例、格式与精确 catalog，补齐已登记的派生读取索引；恢复只核查活动候选及其绑定，不扫描已完成历史。同目录的 `interface.json` 归 `InterfacePreferences` 独立维护，数据库清单、诊断副本与备份均排除该文件并保留原字节；其他未知文件一律阻断。显式完整诊断与维护准入冻结八库、回滚日志与 super-journal 完整文件组并在隔离副本上核验（将副本内绝对 journal 引用重绑定至副本后由 SQLite 恢复，再查完整性、库内外键与跨库关系，并校验全部完成历史；WAL/SHM、未知成员、未知日志头或组外引用均阻断）。
- **恢复预检与 `RecoveryIndex`**：所有 owner 只读准备完成后才能执行恢复（准备期间 SQL 登记修订变化使本批失效），核验通过后发布不可变 `RecoveryIndex`（公开修订随 holds 严格递增，新验证代次或未知状态使旧完成令牌失效）。活动恢复批次上限 10,000 项，已完成历史在完整诊断中按主键每页 128 项分页验证。
- **活动恢复容量预留**：持久受理事务同步预留剩余生命周期容量——最多 10,000 个 journal、65,536 条文件 effects、10,000 条 Job 成员记录（同一物理 Job 关联父执行与配置子 journal 分别计入；执行按调用数与配置槽预留，更新预留正反向 effects）。容量不足返回 `recovery_capacity_exceeded`，绝不抢占已受理任务的恢复或回滚余量；同请求重放不重复扣减。家族完整结束且无 pending effect 后释放活动额度，历史行保留；宿主维护另留最多 3 个 Job 成员余量支持候选失败重启，仅在维护彻底结清且全部 writer 确认停止后释放。
- **创建者与恢复者身份**：受理事务登记真实 creator 的 PID、内核创建时间、映像路径/摘要、SID、提权状态与会话；仅在 creator 已停后查询其 Job 避免延长 `kill-on-close` 句柄寿命。恢复者持有实例独占租约并在首次写入前登记身份，副作用检查仅豁免当前恢复者，早先中断的恢复者仍须证明停止。

## 操作、不可变证据与计划存储

- **不可变句柄与幂等操作**：同一不可变 blob 并发读取在首次校验摘要后共享私有只读句柄（Windows 句柄拒绝写/删，后续 reader 复核物理身份、长度与引用，最后关闭即释放）。`operations` 的 `operationId` 绑定主体、请求摘要与种类（冲突不泄原请求）；compound 接受事务同步写入 operation、journal、隔离与 pending outbox（SQL 成功不代表物理效果完成）。游戏根进程按独立 target/Job 保存，重试产生新调用与根进程。
- **物理 journal 与效果门禁**：`JournalStore` 为 `nexus.execution.journal`/1 的每个 revision 独占创建并刷盘独立文件，通过绑定 runtime 物理身份与 journal ID 的当前用户内核互斥量同步（等待上限 30 秒，锁遗弃后仍须核验完整历史）。物理收据领先 SQL 时仅逐修订向前投影；固定 schema 校验与日志相邻文本关系各保留至多 8,192 条 SHA-256/长度证明（解析图缓存 128 份 / 1 MiB）。`runAttempt`、`updateApply`、`extensionApply` 采用单次持久效果门禁；`prepared`/rev 1 缺失物理日志时，仅在前态、plan、pending outbox 与停止证据齐备时才可补建初始证据并终结为 `notExecuted`。
- **通知分段存储与启动回收**：通知任务定义、目录快照与发布计划以原 JSON 的 SHA-256 与长度标识，`notifications.db` 将其映射至 `blobs/notification-plans` 中的不可变分段与段内偏移，读取核验分段摘要、实例 ID、成员表与逐条摘要（单读作用域缓存原文字节 ≤ 8 MiB，跨操作保留最多 128 个活跃分段物理保护，写事务复核映射并在观测到外部提交后重审）。启动恢复结束后，Host 在独占实例租约与通知库写入保留期内复核分段引用：若存在回收候选，先验证完整发布历史，再按实例 ID、分段成员摘要与物理文件身份回收无引用的封存分段与完整暂存文件；仍被读取的文件留待下次启动，归属不明的残件保留供诊断。
- **冻结计划与配置归档**：`nexus.execution.plan`/1 冻结定义、源修订、物理映像/runtime、任务与预算（同次输入获取按规范路径与身份复用已校验句柄）；`nexus.execution.run-attempt-plan`/1 绑定独立尝试与配置计划（中断尝试保留 `Interrupted`，仅满足冻结 safe、宿主批准、停止、无隔离与预算才可进入 `retryWaiting`）。`FileTreeArchive` 凭 Windows 卷序列号与文件 ID（[FILE_ID_INFO](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_id_info)）区分物理对象，跨卷先备后移且不覆盖未知现场；详细规则见[配置生命周期](../architecture/configuration.md)、[执行](execution.md)与[扩展](extensions.md)。

## 历史记录、账号投影、退役与清理

- **历史与账号投影**：`attempt_receipts` 不可变追加每次尝试的四维事实；`run_records` 存全局最终结果，`account_run_records` 与 `account_history` 在同一终态事务按冻结 `userId` 发布账号投影（单账号启动亦记冻结账号，详情按冻结 `stepIds` 过滤，日志支持 `invocationOrdinal` 按次过滤）。列表按结束时间与 `runId` 升序使用 keyset 游标（默认 50、最多 200 项，时间区间左闭右开）；元数据查询不打开原始大文件并及时释放读取事务。日志目录按有界分段流读取；图片目录按 attempt 与位置分页，保存每帧独立 capture 身份、尺寸、摘要与状态，原 PNG 独立存储不重编码。资产关系在持有已校验原句柄时提交。
- **内容退役与精确清理**：`ContentRetirementService` 为日志与图片（按内容 SHA 退役，多帧共用同一 PNG 共享状态）建立不可变证明并经 `fileCleanup` 受理清理：元数据与四维事实保留，原内容读取返回 `Retired`。活动执行、待恢复引用、通知 `Queued`/`Sending`/`Unknown` 与其他共享引用均保护内容。`nexus.file.cleanup-plan`/1 逐对象核验不递归删除，持有原生 DELETE 句柄期间重查传递引用，遇临时写锁最多重试两次，缺失完成收据保持隔离，无效果取消终结为 `NotExecuted`。

## 秘密、设置与八库备份

秘密使用当前用户 DPAPI 独立文件，SQL 仅存密文引用：通知编辑器在单次只读事务读取同一任务的五项凭据状态并核验可解密性；已有通知任务按 `keep` 更新时批读修订并保持密文句柄至单事务提交（替换/清除走各自准备与恢复流程）。详见[秘密](secrets.md)与[设置](settings.md)。

数据库快照在实例单写门停写窗口内，通过 SQLite backup API 在同一快照生成完整八库（`runtime.db` 为集合入口，独占创建，任一失败保留现场不报成功）；恢复严禁跨实例拼库，且数据库快照不含 `blobs`、`journals`、实例身份与秘密材料（完整备份请停机复制整个运行目录）。原生测试通过 `tooling/nexus.py test --group storage` 在仓外运行。

## 受保护读取、连接池与不可变证据复用

- **文件与实例租约**：同步读取作用域最多持有 64 个目录句柄与 128 个 blob 只读保护（嵌套读取同步交给最内外同实例根作用域，各用 128 项 LRU），目录拒删、叶文件不跟符号链接，释放后重验。实例独占租约固定根目录与全部祖先并持有身份文件保护。
- **连接池与缓存失效**：单实例最多保留 9 个缓存连接（1 个全领域写连接 8 MiB 页缓存 + 8 个按领域复用的只读连接各 3 MiB，合计 ≤ 32 MiB；超出普通开关，退出清空）。只读事务按 SQLite 数据库索引顺序用单条 schema 查询建立共享快照；同库嵌套同步读取借用外层连接。缓存失效按逐库提交推进（独立观察者比对自身连接 `data_version`，禁止跨连接比较）；控制面目录、设置与三计数共用独立内存修订（仅核心业务表成功提交推进）。提交遇短暂 `SQLITE_BUSY` 保留原事务最多重试 3 次 COMMIT（间隔 50 ms，遵循 [SQLite 事务语义](https://sqlite.org/lang_transaction.html#implicit_versus_explicit_transactions)）。每实例发布队列按需维护 1 条后台线程（上限 64 项、上下文隔离）。内容引用预检每批最多 256 候选、历史资产每页 128 行读取。
- **不可变文档与 journal 复用**：≤ 64 KiB 的作业关闭证明、步骤证据、原始输出清单与显式列出的通知不可变文档在私有 blob 保护内复用解码（全局按原字节 8 倍计量上限 8 MiB）；单父 journal 保护上限 256 修订 / 16 MiB（活动 attempt 投影复用见[活动执行读取](execution.md#活动执行读取)）；不可变文本缓存上限 1,024 份 / 4 MiB；契约 schema 图惰性初始化，静态引用并行求值，成功摘要保留 8,192 项。

## 回收引用读取

`BlobReferenceIndex` 按真实 owner 建立传递引用并保全未知内容：已完成 attempt 与已提交配置交换/编辑按计划摘要、修订与规范资源声明复用引用集合（单实例上限 8,192 owner、65,536 引用、32 MiB 计量缓存，变更/退役/淘汰即重验）；未完成 owner 走实时完整证据。无截图运行时的已提交 attempt 由 `CommittedAttemptJournal` 在单事务核验登记、资源、完成操作与终态回执；含截图运行时则沿完整历史保护核验时序。

归档预检先查直接引用，再按候选批次分页遍历历史（每页最多 16 来源 / 256 候选，同批通知引用只扫一次，共用同步历史作用域与弱键目录校验缓存）；预检仅作性能提示，最终受理与删除仍在原生 DELETE 保护句柄内重查完整引用（普通候选全受保护、writer 已停且恢复就绪时，可先发精确候选隔离并在短执行发布段外执行长引用扫描，不阻塞无关业务；退役清理沿用绑定载荷根目录）。自动历史留存遇活动执行、在途通知或未展开通知来源时保留游标等待空闲（未知通知保护其所属运行，不影响其他过期运行退役）；历史到期通过已登记的 `julianday(created_at)` 派生索引定位。冷却与旧树清理见[扩展生命周期](extensions.md)。
