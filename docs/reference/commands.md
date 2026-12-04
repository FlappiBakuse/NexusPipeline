# 工具命令与构建来源

以下命令均在 Host 仓库根目录执行，所有路径参数均须指向本轮任务独占的显式仓外目录，尖括号占位符须替换为真实路径或回执文件。本页整理各子命令的职责与输入；验证范围选择与测试示例见[验证规范](../development/validation.md)，首次编译启动见[开发入门](../getting-started/development.md)。

## 主入口

参数权威以 [tooling/nexus.py](../../tooling/nexus.py) 为准，随时可通过 `--help` 或 `<command> --help` 查询最新选项。

| 子命令 | 核心输入与输出 | 详细参考 |
|---|---|---|
| `snapshot` | `--output`，可选 `--git-commit`；导出冻结源码与身份清单 | [原字节来源](../operations/release.md#原字节来源) |
| `check` | `--scope source` 或 `contracts` | [lint](../development/validation.md#lint) |
| `build` | `--profile test\|production --output`，可重复 `--project` | [typecheck 与必要准备](../development/validation.md#typecheck-与必要准备) |
| `test` | `--group --build-root --output`，可重复 `--method` | [test](../development/validation.md#test) |
| `dependencies` | `--update-locks --build-root`，可选指定项目 | 本页「工具链与依赖锁」 |
| `storage-experiment` | `--build-root --output` | [性能与有界资源](../development/performance.md) |
| `desktop-bundle` | `--runtime-archive --output` | [Electron 模块](../../apps/desktop/README.md) |
| `sdk-packages` | `--build-root --consumer-root --output --cache`，可选 `--compile-only` | [SDK](sdk.md)、[SDK 消费者](../development/validation.md#sdk-消费者与命名职责) |
| `product-publish` | `--build-root --output --runtime-archive --profile` | 本页「完整软件」 |
| `product-assemble` | `--publication-root --output`，可选 `--bundle-root` | 本页「完整软件」 |

`--project` 接受工程名（如 `NexusPipeline.Core`）；测试分组与方法名以当前参数解析器和原生发现结果为准。跨卷、桌面等外部输入仅用于相应选定用例。Web 测试 runner 为独立脚本，参数见[前端验证](../development/frontend-testing.md)。

## 完整软件

`product-publish` 负责产出同源 Windows 单文件发布输入，`product-assemble` 则消费真实的发布回执与已验签插件 bundle 装配应用目录。完整命令见[build](../development/validation.md#build)，三资产与 Setup 打包规范见[公开应用与更新包](../operations/release.md#公开应用与更新包)。

桌面运行时使用锁定的官方 Electron ZIP，SDK 原包由真实生产者与消费者回执绑定。构建通过、原生功能验收与正式发行资格须分别独立记录。

## 工具链与依赖锁

构建、发布与原生测试统一按 [global.json](../../global.json) 解析 .NET 10.0 稳定版 SDK，记录实际版本、安装路径及关键工具字节，中间输出按 SDK 隔离。

日常开发直接使用仓内 NuGet 锁文件；当不同补丁版 SDK 的 ILLink 注入项存在差异时，工具会在仓外派生临时锁文件，应用依赖请求、版本、摘要与依赖边仍严格沿用源码锁。SDK 选版验证见[发布产物与工具链验证](../development/validation.md#发布产物与工具链验证)。

仅在明确的依赖更新任务中执行以下命令更新锁文件：

```text
python -B tooling/nexus.py dependencies --update-locks --build-root <仓外构建槽>
python -B tooling/web_build.py --update-lock --output <仓外构建槽>
```

## 源码快照与回执

源码快照采用 `nexus-source-manifest-sha256-v1-lf` 格式，按 UTF-8 相对路径排序，记录每份文件的原字节大小、摘要与权限模式。仓外构建槽保存不可变清单与去重原字节，复用更新前先校验旧证据。组件编译复用会核对项目闭包、原回执与完整产物，遇到未知 MSBuild 输入时拒绝复用；同一构建槽支持复用上一份成功回执所覆盖的同配置项目子集。Maintenance 的 Host 映像绑定、Uninstaller 的安装器映像绑定以及测试配置的执行权限级别均计入对应项目的构建身份。

未提交源码默认记录 `local-uncommitted` 且 commit/tree 为 `null`；固定 Git 导出另执行逐字节校验。原生测试回执保留原始 TRX、退出码与耗时。来源资格与正式发布的服务端校验详见[发布检查与源码来源](../operations/release.md)。
