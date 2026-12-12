# 执行计划与准入

## 计划构建、选择与冻结输入

- **目标选择（`ExecutionSelectionPolicy`）**：统一展开绑定、脚本、脚本账号与显式队列——单脚本按全局账号顺序与规范 ID 排序，队列保持显式成员顺序；停用项保留独立 `skipped` 原因，不因同账号或同脚本的其他绑定扩大目标；无可运行目标与输入阻断分别返回原因。
- **计划预检与冻结（`ExecutionPlanBuilder`）**：基于实际定义、宿主设置、已保存配置与本机输入生成只读计划（dry-run 不受理也不写现场）。通用脚本配置地址由根身份与相对路径确定（不从外部现场猜测），预检核对快照、契约、归属与单组 32 项配置资源上限；专项入口须具备已发布 provider activation。实际准备复用同一 builder 并在提交前复核定义、设置与配置修订，总计划冻结账号顺序、逐项选择、映像与目录物理身份、命令、资源声明及配置 slot（单次输入准备在同步 draft owner 内复用一次 `ReadWire`）；父 attempt 保存独立配置交换计划与输出目录声明。外部日志在进程启动前记录读取起点。定义 bundle 冻结已解析的有效绑定（覆盖组置关闭，库内原绑定与覆盖保持不变）。历史读取仅验引用与路径语法，不探测当前脚本目录；新计划与 attempt 准备仍持续持有输入租约并核验物理身份、重解析标记、大小与摘要。
- **队列重复项与配置发布**：队列允许同一脚本多次出现，冻结计划为每项绑定分配带选择序号的 `stepId`（供选择、配置槽、provider、依赖、重试游标与日志图片消费，`bindingId` 仍标识账号配置归属）。脚本成功依赖只指向更早的对应脚本项，依赖判定采用 `RetryDecision.ClassifyCollectedPrimary`（保留原始 Engine/Business 事实）。同一次运行中重复出现的绑定共用同一冻结输入，且仅最后一个对应步骤按声明发布长期配置，避免中途改写冻结来源修订。
- **超时与跳过语义**：`totalTimeoutSeconds=0` 表示不限总时长（冻结零预算配最大 UTC deadline，单调时钟继续计量，取消/停止/输出额度与收集时限仍有效；含不限时步骤的队列共享不限时总预算，有限步骤保留自身停止限制），`stallTimeoutSeconds=0` 关闭无输出超时。业务跳过在执行 journal 记录 `binding-skip`（绑定步骤、原因、时间与成功额度日界），不创建 worker Job、进程或配置会话，恢复时分别核验已执行配置的还原收据与未开始配置的原现场。

## 准入队列、预算与受理恢复

`AdmissionCoordinator` 先做幂等重放，再从共享 `ResourceLeaseManager` 获取完整资源预留（扫描、内容准备与持久提交均在短锁外进行，互不冲突的目标可并发准备）。`ExecutionAdmissionService` 组合准备器、事务受理与有界单消费者 inbox：

- **容量与上下文隔离**：待执行集合上限 64 项（含未发布容量预留，满载不影响既有操作幂等重放）；单消费者队列串行完成二次重放检查、SQL 受理、初始 journal 物化、隔离发布与所有权移交，回调不持队列锁，随后执行消费者按容量并行拉起原生任务。每项发布独立捕获/恢复调用方 `ExecutionContext`（排空不继承首项，显式抑制则用空上下文）。
- **单调时间预算**：首次 builder 准备前捕获单调时间戳并随 draft/prepared 移交，配置准备、排队与重试共用同一预算；冻结 deadline 只缩不延，墙钟回拨无法延长时间窗口。
- **受理事务与失败收敛**：新 `execution.start` 仅从 builder 的不透明 draft 受理，同一 SQL 事务核对目录、设置、配置与绑定修订、契约、manifest 引用与资产关系；受理回执只读不可变计划与启动来源，不读运行中可变输出。SQL 失败不消耗操作；受理后失败先置恢复索引为未知再核对现场——仅确认已停止、未进效果且无效果的 attempt 可收口为 `notExecuted` 并标操作完成，已见输出或未知效果则保留隔离。初始 `Prepared` journal 与受理记录同时提交。已绑定配置组的停止父 attempt 可在 `Sealed` 态保留 `Prepared` 等待专用快照收尾 intent（只读预检先验语义，损坏 intent 不推进 SQL）。受理前取消无运行身份也不生成历史；取消操作与派发关闭在同一个 SQLite 事务提交。已受理取消立即发布 `cancellationRequested` 并卸载预览，卡片保留至真实收尾完成。

## 执行运行、日志管道、判定与专项观察

`StepWriterScope` 挂起创建进程、先持久登记完整身份再恢复运行（配置步骤复用同一实际 Job 形成父子独立停止闭包）。冷启动先核验旧执行 owner 已退出：旧 writer PID 被受限新进程复用时，仅当有界内核进程快照证明创建时间不同才判旧身份已停（查询失败或同创建时间仍为未知）；普通 worker 及其配置组缺完整停止或输出收据时只冻结派发并隔离相关资源，状态与诊断入口保持可用。

- **日志捕获与判定**：`stdout`/`stderr` 采用显式继承句柄、有界解码与有界队列写入不可变 content，记录来源、偏移与 EOF（丢弃、错码或超长行记不完整，日志写失败不阻塞输出也不补业务成功）。配置文件日志时判定读取文件流，数据专项同时接收带来源标记的管道与文件事件（补充管道错码时以新纪元结束该来源）。Core 的 `AttemptBusinessJudgement`、`AttemptFactsPolicy` 与 `EnteredAttemptRecovery` 分别负责判定累积、四维汇总与中断收口；结果发布在实例有界提交序列（最多 64 项）内先持 writer 锁再查最新取消状态，确保取消先受理时不追加业务成功。运行进度的 `steps[].logRoles` 仅列 `main` 及实际声明的 `preHook`/`postHook`。
- **多轮调用与专项观察**：普通失败在同一逻辑步骤按上限派生有限 `invocation`（保留所有历史 Job、配置会话与证据，终态日志按调用序聚合，单绑定总超时以 `execution_binding_total_timeout` 阻断重试）。编译型 adapter 计划冻结 compiler 安装锁、来源选择、完整产物与原生资源（`CanExecute=false` 拒绝受理），纯数据专项的只读资料由 `SelectedProjectSource` 冻结。正式 TaskAdapter 结束后的观察与重试仅读冻结 RunState 与实际输出（仅保存本轮已选任务结果，未知任务使观察不可用）；八个日常专项收尾按进程终态与冻结选择归并——已选已识别任务缺日志或终态记失败，仅正常跳过不累计成功次数，未识别任务在自然退出且日志完整时确认已核验范围成功。有限重复业务任务通过 `repetitionLimit` 与 `completedRepetitions` 由 Host 推导 `repetitionOffsets`（缺证据、回退或超限禁止重试），数据适配器可声明 `repetitionSelector` 由 Host 暂写剩余差值并在恢复时重验。

## 截图运行时、目标控制与实时预览

- **冻结截图运行时与 PC/Android 归档截图**：含截图能力的计划冻结 `captureRuntime`（单文件 Host 使用 `brokerDeployment: singleFileHost` 冻结整个已核验单文件，多文件宿主入口 NexusPipeline.exe 核对 NexusPipeline.Host 的 DLL、deps、runtimeconfig 和依赖闭包的物理身份及 SHA-256，失败返回 `execution_capture_runtime_unbound`）。默认每步 1 张（≤ 8 MiB、5 秒期限），显式受信 PC 批次支持 2–200 帧（单帧 ≤ 8 MiB、总计 ≤ 64 MiB、30 秒期限，单 attempt 总帧数不超 4,096 图片目录上限），Android 维持单帧。PC 截图助手嵌套在主进程 Job 内，先停助手再封主停止闭包最后发布 `collected`；Generic ADB 仅执行固定 `-s <endpoint> exec-out screencap -p`，严检 PNG CRC/chunk/像素/单一 zlib 成员；MuMu 依次执行前检查、抓图、后检查并受 5 秒期限约束。图片目录由 `ImageCatalogProjection` 按 attempt 独立投影，普通分页不读 PNG，显式读原图时复核完整证据链；恢复只对账原图绝不重拍。
- **PC 与 Android 目标控制**：PC 目标使用独立 Job，预存在游戏不归宿主所有，结束时须核验完整进程族、角色、映像与原 Job 才允许保留交接。`TargetFactsPolicy` 汇总主步骤、目标阶段、清理与有序命令（设备关闭要求最后两条连续命令均确认离线）；Android 命令在独立 Job 内执行并共享输出额度，同步核验与准入持有短租约（不跨 await）。
- **实时预览域与内存缓冲**：每个 step 首次实时预览建立独立受控 Job domain（关闭即杀、上限 64 进程 / 256 MiB 内存），短助手嵌套于内且不混入主进程历史 PID；父 journal 仅追加一条 `open` 与一条 `closed` 内联记录；step 收集前先撤销全部预览并排空 domain。PC、Android 与 MuMu 的实时 PNG 全程在内存接收与校验（每帧 ≤ 8 MiB，PC 多帧只取首帧），零临时文件或 blob 落盘。

## 活动执行读取

`AttemptReadSession` 由运行 session 与实例租约共同拥有（最多 64 个并发读取 owner），负责持有同一 attempt 的冻结输入、总执行图与持续只读 journal 前缀保护（单 owner 沿用 256 修订 / 16 MiB journal 保护及 256 项 / 16 MiB LRU blob 保护，超限或淘汰后回退完整校验；冻结输入、定义与原始输出按原拥有期保留）。

- **增量校验与记忆缓存**：新修订从已验证结构游标增量校验并整体成功后发布新游标；`StepEvidenceReader.Context` 与 `AttemptWriterState` 借用当前 owner 避免重复回放旧前缀（嵌套切换后自动恢复）。单次同步验证最多复用 2 个原始修订、32 个视图与 4 MiB 派生文本；活动 attempt 另由 `AttemptReadMemo` 缓存作业、结果、覆盖、重试与不可变投影视图（每 owner 上限 1,024 项 / 256 投影 / 每份 32 视图，全局按原文本 8 倍 + 派生文本 4 倍计量上限 64 MiB，保护结束即清空，绝不缓存当前 SQL、进程或副作用授权）。
- **协同复用与新鲜度底线**：同步日志收尾、重试来源核验、适配器配置/投影校验、编译执行输入读取与终结/完成动作读取均共用活跃同步保护，并在异步等待前释放读取作用域；执行投影仅增量校验新增预览修订；日志目录与重试证据可将仍受保护的已提交终态传给 `ForJob` 复用。判定日志增量维护有界尾部（最多 64 个 manifest 结果、128 个分片保护 / 16 MiB），仅消费增长前缀。所有共享读取仍严守实时新鲜度：SQL 登记、取消状态（停止轮询按运行库提交变化或 `data_version` 刷新）、进程、Job、停止证明、资源租约与副作用门禁每次均按实时事实核对，独立历史访问与冷恢复一律重新完整核验。

## 文件日志检查点

采样时读取旧检查点并核对连续前缀。新检查点由已核对的重叠范围和本轮实际交给记录器的新增字节组成，最多 64 KiB。截断、改写、轮转和最终采样沿用相同的来源与顺序判定。
