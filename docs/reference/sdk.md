# SDK 导出与身份

公共 SDK（Extensibility）当前固定为 `0.1.0`，Host 应用与官方插件产品版本号各自独立维护。`contracts/schemas` 是唯一 schema 权威，`contracts/sdk-exports.json` 显式将每份 schema 划分为插件导出、控制面、内部或共享定义；出现未分类 schema、未登记引用或未知动态引用时，生成器直接拒绝。

## 导出闭包与类型隔离

插件导出包含显式根文档及其精确引用闭包。插件导出拒绝引用内部文档。打包阶段导出的公共契约闭包只保留必要定义或属性，片段根文档使用 `not: {}` 拒绝整文档输入，确保不会借此暴露内部 plan、journal、数据库或恢复 DTO。公共 C# 与 TypeScript 消息由该闭包生成，其余 wire DTO 生成在 Platform 的 `Serialization.Protocol` 中；Core 不引用这两类 wire DTO，控制面类型也不会默认进入插件 API。公共契约闭包不在源码树内重复入库，而是由 `sdk-packages` 在仓外暂存后随 `.nupkg` 打包并核验。

## 兼容身份与来源指纹

- **公共兼容身份（`contracts/fingerprint.json`）**：综合公共 schema 语义、UI ABI、真实 .NET 公共 API/ABI 描述与真实 TypeScript 声明输出计算。无语义影响的注释或内部格式变化不改变兼容身份；凡涉及公开字段、接口、约束、常量、布局、签名或必要属性变更，指纹必将改变。计算时排除 `SdkIdentity.ContractFingerprint` 自身值以避免自引用。
- **API 描述**：契约指纹读取 `contracts/sdk-public-api.json` 与 `contracts/sdk-frontend-api.json`。前端描述由锁定的 TypeScript 编译器从输出声明生成。源码、产物摘要与实际消费者验证分别记录。
- **完整来源溯源**：构建、打包与发布均通过 `source_snapshot.py` 实时保存整仓快照、逐文件清单与二进制指纹，消费者通过 `contracts/sdk-source-lock.json` 锁定实际包摘要与源码快照摘要（不再在源码树额外入库静态来源清单）。来源快照变化与公共兼容破坏是两个概念，不能仅因内部实现源码变化就拒绝插件加载。

## 刷新、打包与消费者校验

修改公共 API 后，运行以下命令刷新生成物与指纹：

```text
python -B tooling/sdk_refresh.py --output <仓外生成工作区>
```

该工具依次生成消息形状、冻结源码、编译 TypeScript 声明、重建前端 API 描述并重算契约身份。生成回执记录来源与命令日志。随后执行 `contract_codegen.py --check`、`check --scope contracts`、正式构建与消费者验证。

前端 `npm run build` 与 `prepack` 会核对实际输出声明。在支持 `DeterministicTimestamp` 的 .NET SDK `10.0.400+` 上，`sdk-packages` 使用固定 UTC 时间戳打包。后端 SDK 打包可使用 Extensibility 的定向构建回执，源码须与冻结导出逐字节一致。

平铺消费者构建槽必须显式指向同一冻结源码根并校验 SDK 源码与依赖锁；普通包消费者只读取发布的 `dist` 与固定 API，不依赖仓外私有工具。独立消费者编译归入 `typecheck`，运行消费者、前端生命周期及受影响加载/拒绝路径按[SDK 消费者与命名职责](../development/validation.md#sdk-消费者与命名职责)按需选用并如实记录结果。

## 有限重复任务的 SDK 声明

- **编译型任务**：通过 `task.repetitionLimit` 声明总重复次数，观察阶段返回 `completedRepetitions`；续跑起点由 Host 在观察请求及执行项目 `selection` 的 `repetitionOffsets` 中提供。worker 须核对任务身份、原总次数与已完成次数，只执行剩余次数并保留原有绝对次数编号。
- **原版进程任务**：在 `task.projection.repetitionSelector` 声明与任务开关同属一份配置资源的总次数字段。Host 依据前次完整观察计算剩余次数并临时投影，适配器则结合 `repetitionOffsets` 复核本次原生终态并报告累计完成次数。
