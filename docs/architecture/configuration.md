# 配置生命周期

本页说明配置在准备、运行、同步与编辑过程中的生命周期流转；快照数据结构、CAS、字节补丁与原生编辑协议详见[配置存储与编辑协议参考](../reference/configuration-storage.md)。

## 四类配置事实

| 事实 | 归属与用途 |
|---|---|
| 冻结来源与绑定 | 执行准入阶段固定的绑定关系、权限、任务意图与预算 |
| 当前调用输入 | 配置准备阶段为本次实际进程物化的确定输入内容 |
| 上一调用活动输出 | 真实 writer 产生，经停止核验、校验并封存后供同次普通重试接续 |
| 账号长期 publication | 持久化保存的配置修订快照，供后续独立运行使用 |

运行或编辑开始前，外部脚本目录的原始现场会被独立保全，并在结束后完整还原。是否更新账号长期快照由长期保存策略决定，而同一次运行内的活动输出接续则由当前运行会话独立管理。

配置运行首次替换上游资源前将原始文件和目录复制到 `runtime/data/backups/active_<总运行短ID>/files/`。独立编辑使用 `active_edit_<编辑会话短ID>/files/`。两者同步提交 `nexus.db` 的备份完成标志及各资源的三态和 XxHash64 指纹。`manifest.json` 供人工查阅。恢复按数据库登记与冻结目标核对根、声明及父目录物理身份。备份不完整、目录身份异常或现场无法核实时保留内容。完成全部还原后删除备份。活动输出封存与同次重试使用独立的运行证据。

## 首次建立与主动读取

当通用脚本绑定尚无保存快照时，`ExecutionAdmissionPort.Identity` 会在新操作准备阶段调用 `InitialConfigurationSnapshots.Establish`，从已声明且验证有效的原配置文件建立初始快照。对于已有操作先核查原结果，已有快照则保持原值；定义、资源声明、绑定修订与批量原子提交均同步核验。

用户主动触发「读取现有配置」走独立导入用例：仅更新明确绑定的账号快照，不启动脚本，也不写入上游原文件；遇到未知路径、缺失文件或空内容时直接拒绝，不会生成默认空快照。专项脚本的来源识别与前置检查由各自专项声明约束。

相关代码：[ExecutionAdmissionPort.cs](../../src/platform/Storage/Execution/ExecutionAdmissionPort.cs)、[InitialConfigurationSnapshots.cs](../../src/platform/Storage/Configuration/InitialConfigurationSnapshots.cs)、[ConfigurationImportService.cs](../../src/platform/Storage/Configuration/ConfigurationImportService.cs)。

## 普通重试接续

同一次 run 内发生普通失败时，下一次 invocation 直接接续上一次调用封存的有效活动输出（例如上一轮进度从 0 推进到 1 后失败，下一轮从 1 继续并写入 2）。每次调用仍使用独立的原生 Job、配置会话、输出采集与原现场还原；原始冻结意图继续约束任务范围、绑定关系、权限与预算。

即便关闭了长期保存开关，活动输出在同一次运行的普通重试中仍会正常接续；运行最终是否推进账号长期修订仍遵循既有同步策略。跨 run、独立队列项以及冷恢复后继则各自走独立准入。

相关代码：[ConfigurationRunPreparation.cs](../../src/platform/Storage/Configuration/ConfigurationRunPreparation.cs)；重试身份与分类规则见[状态、普通重试与冷恢复](state-and-retry.md)。

## 自动同步

运行中初次同步检测在脚本实际运行满 15 秒后尝试一次；结束同步为独立触发，不会因总耗时短于 15 秒而直接跳过。同步失败时保留旧快照并公开诊断原因：

- 来源缺失、内容为空、格式非法，或物理对象身份/稳定性核验失败时，拒绝发布。
- 合法的非空单文件允许内容变得更紧凑，字节数缩减比例不作为单独拒绝条件。
- 对于目录配置，当文件数量满足 `candidateFiles * 2 <= savedFiles` 时拒绝异常收缩；文件/目录形态冲突同样拒绝。
- 文件物理身份、资源声明、writer 停止事实、配置修订与 SQL 事务均继续由原 owner 核验。

规则权威：[FileTree.cs（`ConfigurationSynchronizationPolicy`）](../../src/core/Configuration/FileTree.cs)。

## 编辑、补丁与配置修复

已有绑定的「编辑配置」使用已绑定的程序与资源，保存与取消都会等待真实 writer 进程停止并还原外部原现场：保存发布受授权的新输出，取消则保持原快照不变。

专项配置修复绑定候选摘要、当前插件安装/绑定/配置修订及精确写范围。运行期阻断诊断由执行准入拦截；合法修复提交时会重新核验候选，受保护字段与越权写入一律拒绝。结构化补丁只替换受授权的目标值，其余字节原样保留。

专项首次选择配置时通过已安装 adapter 解析候选，在同一配置批次内原子提交初始快照与绑定来源；`$script-source` 记录不可覆盖的绑定来源，供原生编辑、来源发现与任务计划共用。所有写入继续通过原 `operationId` 支持结果查询与幂等重放。

相关代码：[TaskAdapterService.cs](../../src/platform/Storage/Extensions/TaskAdapterService.cs)；补丁格式权威：[config-patch.schema.json](../../contracts/schemas/config-patch.schema.json)。

## 验证要点

根据本次修改按需勾选对应假设——如首次自动快照、`0 → 1 → 2` 重试接续、单文件合法紧凑化、目录文件数恰好减半拒绝、编辑取消还原、合法配置修复等——合并纳入[统一验证计划](../development/validation.md)。仅当改动触及原生恢复或跨卷场景时，再补充对应原生验证。
