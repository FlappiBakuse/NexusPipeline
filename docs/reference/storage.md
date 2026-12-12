# 运行目录与状态存储

`runtime/instance.json` 记录实例 ID 和 `dataFormatVersion`，`instance.lock` 独占同一实例。用户文件位于 `runtime/data`，包括 `config`、`judgements`、`profiles`、`logs/host`、`logs/runs`、`screenshots`、`plugins`、`attachments` 与 `backups`。`runtime/secrets` 保管 DPAPI 密文，`extensions` 保存插件载荷及可独立核验的安装回执，`temp` 保存下载、文件交换和工作副本。

## 源码位置

共享存储内核包含 [SQLite](../../src/platform/Storage/Sqlite)、[文件与归档](../../src/platform/Storage/Files)和[恢复](../../src/platform/Storage/Recovery)。配置事务位于 [Configuration](../../src/platform/Configuration)，各用例的持久化职责见[用例归属](../architecture/storage-owners.md)。

## JSON 配置

`data/config` 包含 `settings.json`、`interface.json`、`notifications.json`、`roots.json`、`accounts.json`、`scripts.json`、`bindings.json`、`queues.json`、`schedules.json` 和 `emulators.json`。文件采用缩进的 UTF-8 JSON 和 LF 换行。单文件写入先同步同目录的暂存文件，再原子重命名。跨文件更新先写完全部暂存文件，再发布 `.commit-pending.json` 并逐一重命名，完成后记录目录修订并移除提交标记。重启按标记和已发布的文件内容继续，随后验证引用关系。

宿主设置和自动化定义从配置文件读取。删除账号会同时更新账号与绑定文件。删除脚本会同时更新脚本、绑定及引用该脚本的队列。判断源码位于 `data/judgements`，`scripts.json` 用 `judgementScriptPath` 记录文件名。Host 将源码内容计入定义修订，自动调度遇到缺失或无法读取的源码时暂停。执行尝试使用准备时冻结的源码文本。

本机 `GET /control/v1/runtime/storage` 返回配置快照、外部编辑感知的修订号和逐文件诊断。`POST /control/v1/runtime/storage/config` 接受该 `expectedRevision` 及以文件名为键的 `changes`。发生冲突时可刷新，或在明确覆盖时传入 `overwrite: true`。发现语法和引用错误时保留文件字节，并在 `/control/v1/status` 的 `storage` 中报告位置与自动化准入状态。宿主设置损坏时启动监听限于 IPv4 回环地址。

控制台顶栏显示损坏文件、行号和原因。本机可定位源文件，修复后点「重新检查配置」。设置页可打开数据、配置和宿主日志目录，运行详情提供对应日志和截图目录，脚本编辑页可定位保存后的判断源码。`POST /control/v1/runtime/storage/open` 接收资源类型和资源标识，由 Host 核对文件归属与重解析点，通过资源管理器打开目录或选中文件。

## WAL 状态库

执行终态写入后依据待投影的尝试记录发布 `run.json` 和历史索引。正常启动只处理仍待恢复或发布的尝试。账号摘要按绑定、账号和脚本查询 `binding_latest_results` 索引。坏库恢复在后台逐条重建历史索引，关闭时可停止重建，下次启动继续处理。

`runtime/state/nexus.db` 使用 WAL、`synchronous=NORMAL`、内存临时存储、5 秒 busy timeout 和外键校验。当前 [SQLite schema](../../src/platform/Storage/Sqlite/NexusStateSchema.sql) 定义 56 张表。历史运行、步骤、账号与绑定最近结果属于可重建索引。操作去重、秘密字段、通知投递及来源、日程水位、待重试项与活跃备份标记保存持久事实。通往外部动作的写入可提高同步强度。数据库支持在线备份与 `PASSIVE` checkpoint。

启动发现数据库损坏时把原库及伴随文件改名保全，再重建状态库。删除状态库也会触发受限恢复。此时仍可浏览、诊断和修复配置。核对原先的外部操作后，本机可向 `/control/v1/runtime/storage/confirm-recovery` 提交 `{"confirm":true}` 解除恢复限制。配置诊断继续约束依赖相关文件的工作。

## 业务事务与启动准入

Job 关闭回执随 writer 归属写入 `journal_writer_job_closures`。编辑输出 JSON 与引用它的操作状态在同一事务写入 `configuration_edit_outputs` 和 `operation_state_versions`。恢复按操作 ID 校验回执、编辑输出摘要和 writer 归属。

`NexusStateDatabase` 提供实例级写事务。自动化回执、配置修订与会话、运行状态、记录、扩展、设置和维护共享同一个事务。SQLite 原生外键在提交时核验跨领域引用。写操作由实例写门串行化，最多允许 64 个活跃和等待请求，等待上限 2 秒。

插件文档写入 `runtime/data/plugins/<extensionId>/*.json`，图片保存在各插件的 `images/` 目录，使用 PNG、JPEG 或 WebP 扩展名。数据库记录文件摘要、版本、图片引用和操作回执。写入先暂存新文件，持久提交索引和文件发布记录，再原子替换文件。启动继续处理已提交的文件发布。最后一个引用移除后清理对应图片。

- **普通启动与完整诊断**：正常启动在实例租约内核验 `nexus.db` 的实例 ID、`PRAGMA user_version=1` 和 SQL 结构。维护准入通过 SQLite 在线备份创建隔离副本，在副本内核查完整性、外键与恢复事实。
- **恢复预检与 `RecoveryIndex`**：所有 owner 只读准备完成后才能执行恢复（准备期间 SQL 登记修订变化使本批失效），核验通过后发布不可变 `RecoveryIndex`（公开修订随 holds 严格递增，新验证代次或未知状态使旧完成令牌失效）。活动恢复批次上限 10,000 项，已完成历史在完整诊断中按主键每页 128 项分页验证。
- **活动恢复范围**：单库索引查询未提交的操作和维护交接。配置子操作以父执行 ID 关联，恢复读取同一执行家族；历史操作留在 SQLite 中供显式诊断。
- **创建者与恢复者身份**：受理事务登记真实 creator 的 PID、内核创建时间、映像路径/摘要、SID、提权状态与会话；仅在 creator 已停后查询其 Job 避免延长 `kill-on-close` 句柄寿命。恢复者持有实例独占租约并在首次写入前登记身份，副作用检查仅豁免当前恢复者，早先中断的恢复者仍须证明停止。

## 操作、不可变证据与计划存储

- **冻结载荷与幂等操作**　计划、回执及小型证据存于 `runtime_payloads` 或对应业务表。读取校验字节长度和摘要，业务事务内写入的载荷与该事务一同提交或回滚。`operations` 的 `operationId` 绑定主体、请求摘要与种类。受理事务写入操作、恢复状态和隔离。配置交换的步骤回执与操作状态一同持久化。游戏根进程按目标与 Job 保存，重试产生新调用与根进程。
- **零引用回收**　普通启动完成当前恢复后，在控制面及后台写入方启动前，按同一事务内的业务表引用以及可达载荷的嵌套引用回收零引用行。维护交接、服务热重启及等待历史重建或恢复确认时跳过此过程。删除提交后执行 `wal_checkpoint(PASSIVE)`，正在读取或备份的 SQLite 快照可继续读取其已有视图。
- **操作状态与效果门禁**：SQLite 保留受理后的当前修订与用于恢复的状态。追加时校验新状态及其相邻转换，读取当前状态直接按操作 ID 查询最新修订。标记外部文件动作开始时使用同步提交。补建初始状态仍须核对前态、计划、待处理效果和 writer 停止证据。
- **通知配置与投递**　当前任务和渠道从 `runtime/data/config/notifications.json` 读取。新任务提交时核对渠道秘密 ID 与当前字段一致。已接受的投递正文和状态存于 `nexus.db` 的 `notification_deliveries`，投递的冻结任务输入和操作回执分别存于 `notification_inputs` 与 `operation_deduplication`。发送前同步提交 `Sending`，停机后仍无法核定结果的投递保留 `Unknown`。
- **冻结计划与配置交换**　执行计划冻结定义、源修订、映像、任务与预算。尝试计划绑定本次配置交换和准备结果。普通文件在复制过程中核对摘要，恢复在写回外部目标前核对物理身份和 writer 停止证据。详细规则见[配置生命周期](../architecture/configuration.md)、[执行](execution.md)与[扩展](extensions.md)。

## 历史记录、账号投影、退役与清理

- **每日统计投影**：`script_run_records` 以 `(run_id, script_id)` 为主键，在历史归档索引事务中从冻结步骤和最终尝试选择重建每个脚本的业务结果。脚本统计用 `run_records_ended` 限定结束时间，并排除已退役历史。通知终态统计使用 `notification_deliveries_terminal_summary` 部分覆盖索引按更新时间查找 `Sent` 和 `Failed`，通过 `notification_saved_tests.delivery_operation_id` 的唯一索引排除手动测试投递。
- **历史与账号投影**：`attempt_receipts` 不可变追加每次尝试的四维事实；`run_records` 存全局最终结果，`account_run_records` 与 `account_history` 在同一终态事务按冻结 `userId` 发布账号投影（单账号启动亦记冻结账号，详情按冻结 `stepIds` 过滤，日志支持 `invocationOrdinal` 按次过滤）。列表按结束时间与 `runId` 升序使用 keyset 游标（默认 50、最多 200 项，时间区间左闭右开）；元数据查询不打开原始大文件并及时释放读取事务。日志目录按有界分段流读取；图片目录按 attempt 与位置分页，保存每帧独立 capture 身份、尺寸、摘要与状态，原 PNG 独立存储不重编码。资产关系在持有已校验原句柄时提交。
- **媒体留存**　直接按运行退役日志或截图，先在 `run.json` 和状态库发布退役事实，再删除受控目录中的对应媒体文件。历史结果和媒体元数据继续可读。活动执行、待展开的通知、状态为 `Pending`、`Sending` 或 `Unknown` 的投递以及打开的媒体读取租约保护对应运行。

## 秘密、设置与数据库备份

秘密使用当前用户 DPAPI 独立文件，SQL 仅存密文引用：通知编辑器在单次只读事务读取同一任务的五项凭据状态并核验可解密性；已有通知任务按 `keep` 更新时批读修订并保持密文句柄至单事务提交（替换/清除走各自准备与恢复流程）。详见[秘密](secrets.md)与[设置](settings.md)。

数据库快照通过 SQLite Online Backup API 生成独立的单库文件，读取 WAL 中已提交的页面。完整实例备份请在程序停止后复制整个运行目录，保留实例身份、用户文件、插件以及凭据。原生测试通过 `tooling/nexus.py test --group storage` 在仓外运行。

## 受保护读取与连接池

- **文件与实例租约**　同步目录作用域最多持有 64 个句柄。目录拒绝删除共享，叶文件读取拒绝重解析点。实例独占租约固定根目录与祖先，并持有身份文件保护。
- **连接池与缓存失效**：单实例最多保留 9 个缓存连接。写连接保留 8 MiB 页缓存，8 个只读连接各保留 3 MiB。只读事务在第一条读语句建立 WAL 快照，后续提交可在该快照存续期间完成。业务缓存按关注的表更新修订，独立观察者通过同一连接读取 `data_version`。发布队列按需使用一个后台线程，队列上限为 64 项。
- **清理归属**　自动化附件和密文候选逐对象核验路径、物理身份和各自的业务引用。自动历史留存通过创建时间索引定位过期运行，并在通知结算和媒体读取结束后推进。

## 历史回收游标

每页按运行 ID 顺序读取最多 32 个已到期的首尝试候选，读连接随即释放。回收仍逐项核对结束日期、当前设置、媒体读者和未决工作，处理完当前项再推进游标。日期边界、设置变化、新终态及中断续做会废弃未消费的页。
