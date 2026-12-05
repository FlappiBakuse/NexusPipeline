# 最小实现对应的统一定向验证

**执行时机：先集中完成本次任务在两仓的全部代码、必要断言与文档修改，再统一运行本页规定的验证计划。** 不要每完成一张小任务卡就跑一次完整的 `lint` / `typecheck` / `test` / `build`，也不要出于“保险”默认跑全仓或全部插件。

本页维护验证职责划分、范围选择原则与当前命令；通用开发顺序见 [CONTRIBUTING](../../CONTRIBUTING.md)。以下命令均按本次改动按需选用，不要求整页逐条执行。

## 四类结果

| 类别 | 回答的问题 | 应包含 | 不计入这里 |
|---|---|---|---|
| `lint` | 代码与依赖规则是否满足 | 文本格式、命名与模块边界、生成一致性、文档链接 | 针对私有结构的“产品测试覆盖” |
| `typecheck` | 类型签名与实际消费方是否一致 | TS/Vue 类型检查、C# 编译诊断、受影响的公开 SDK 消费者 | 自造 JSON 字面量往返的业务 PASS |
| `test` | 选定的产品或逻辑假设是否成立 | 真实输入、输出、持久状态、授权副作用与容量边界 | 固定索引名、对象引用、DOM 数量或内部写入次数 |
| `build` | 当前输入能否产出可运行产物 | 必要编译、静态资源、worker/桌面/安装器闭包与清单 | 未实际运行的业务验收、测试方法数量对账 |

这四类职责并不对应四个独立的 CI job，也不要求 C# 为 `typecheck` 和 `build` 编译两次。同一次编译既可以产出类型诊断也可以生成构建产物，只需分项归类记录；测试所需的编译步骤记为 `preparation`，不能算作测试本身通过。

## 先选假设，再选验证层

好的断言在内部实现被替换、但用户可见结果不变时仍应保持通过。重点守住核心产品底线：不跑错任务、不串账号、不丢配置、不重复发送外部请求、不越权，以及不会因大量历史数据而无限读取。

| 本次影响 | 最低有效证明 | 何时才扩大到更高层 |
|---|---|---|
| 纯重试或同步规则 | 当前生产规则与独立输入向量 | 仅当“规则是否被正确调用”本身属于本次缺陷时，补一条实际消费链 |
| 文件/SQL 恢复或大库删除 | 隔离原生资源与真实持久入口 | 不用全平台矩阵替代单一归属边界验证 |
| UI 表单误提交或深链 | 真实组件组合、真实路由与身份 | 仅当原生窗口或桌面桥确实参与时，才增加 Electron 场景 |
| 专项插件入口、日志或修复 | 固定上游向量与实际 adapter | 仅当 Host 消费诊断、授权或修复时，补原包集成 |
| 公共 SDK 或元素 ABI | 受影响的真实消费方 `typecheck` 与行为 | ABI 未变时不自动扩大到全部插件 |
| 启动与安装入口 | 同源实际 Windows 产品及受改入口 | 仅当触及更新或卸载路径时，才补相应原生场景 |
| 纯文档修改 | 核对受影响链接、真实命令与状态一致 | 不为文字修正去构建完整产品 |

当“外部发送次数”或“当前页请求量”直接表达“不能重复发送”“读取必须有界”等产品承诺时，属于合理的产品断言；应当剔除的是无产品依据的内部实现精确次数，而非所有数量断言。

## 当前命令：路径与源码身份

以下命令均在 Host 仓库根目录运行，请先将路径变量替换为本机显式仓外目录：

```powershell
$NexusBuildRoot = 'C:\NexusWork\nexus-validation\host-test'
$NexusReportRoot = 'C:\NexusWork\nexus-validation\reports'
```

可复用本轮拥有的构建槽以共享依赖缓存；测试报告则必须写入本次新建的目录，严禁将来源不明的非空目录作为输出路径。源码身份由当前工具按文件原字节自动计算；未提交的工作树记为 `local-uncommitted`，参考 HEAD 单独记录。

### lint

静态源码与契约检查入口：

```powershell
python -B tooling/nexus.py check --scope source
python -B tooling/nexus.py check --scope lint --build-root <build-root>
python -B tooling/nexus.py check --scope contracts
```

`source` 检查负责验证文本编码与换行、Python 语法及已登记的生成物一致性（PR 优先复用原生构建阶段已执行的源码检查，其余场景独立运行一次）。`lint` 使用 Host 构建槽中的 Boundaries 程序和锁定的 Web 依赖，运行 Python、前端、Roslyn 语法和语义检查以及源码边界检查。前端构建另行检查 TS/Vue 语法、组件依赖边界与类型；命名及文件职责划分由代码审查把关。

按改动范围选用检查：契约未变时无需为了凑齐四项而重复跑 `contracts` 检查。若 schema 或权威定义确有变化，应在编码阶段通过权威生成器更新目标文件，再到统一验证阶段核对一致性；切勿通过手工修改生成物或旧指纹让验证阶段悄悄改动源码。

当前 AST、程序集边界与生成一致性检查所需的工具可共用一次编译；构建脚本中合并执行的各项职责分项报告，保留各自的依赖与边界校验结果。

### typecheck 与必要准备

Web 端支持只准备锁定工作区而不运行 Vite 或 `vue-tsc`：

```powershell
python -B tooling/web_build.py --prepare-only --output $NexusBuildRoot
$NexusWebProject = Join-Path $NexusBuildRoot 'web-workspace\apps\web'
Push-Location $NexusWebProject
try {
    node .\node_modules\vue-tsc\bin\vue-tsc.js --noEmit
} finally {
    Pop-Location
}
```

仅在本次任务涉及 Web 类型或组件依赖时执行。该工作区严格绑定当前冻结源码，不能借用另一份 checkout 的 `node_modules` 冒充同源。前端 AST 命令与浏览器参数见[前端验证参考](frontend-testing.md)，请按所改产品边界选择原生与完整验收范围。

Web 回执的 `preparation` 字段记录本次依赖准备命令的 `PASS`、`FAIL` 或 `NOT_RUN`；复用已有浏览器产物时，编译证据沿用 `originalReceipt`。

C# 可按具体工程名定向编译，例如纯 Core 改动：

```powershell
python -B tooling/nexus.py build --profile test --project NexusPipeline.Core --output $NexusBuildRoot
```

`--project` 接受工程名（而非 `.csproj` 路径）。如果后续选中的原生测试会自动准备同一编译闭包，则直接由测试入口准备一次即可，无需提前重复编译。公开 SDK 未变化时，不默认重建所有独立消费者。

当仅需 SDK 编译或打包输入时，`sdk-packages --compile-only` 会产出真实的 SDK 与独立消费者编译回执，可直接供 Plugins 的导入流程消费。该模式下 `status=PASS` 仅代表编译范围通过，`validationMode=compile-only` 时 `runtimeConsumers` 与 `lifecycle` 保持 `NOT_RUN`。不要为了取得导入资格无条件补跑运行时消费者或插件生命周期，仅在选中相关产品假设时追加。依据见 [sdk_packages.py](../../tooling/sdk_packages.py) 与 [Plugins import_sdk.py](https://github.com/FlappiBakuse/NexusPipeline-Plugins/blob/5f88763ca4f49836b0bead262dad4acfacaebb63/tooling/import_sdk.py#L18-L40)。

### test

先汇总任务所需的全部产品假设与对应测试方法，再调用当前测试入口的 group/method（以下仅演示定向方法语法，不代表所有改动都需运行预算测试）：

```powershell
python -B tooling/nexus.py test --group core --method NexusPipeline.CoreTests.RetryBudgetTests.KeepsOriginalDeadline --build-root $NexusBuildRoot --output $NexusReportRoot
```

原生分组支持重复传入 `--method`，一次提交同组多个测试方法；Python 分组当前接受单个完整方法 ID。请以当前 runner 的实际选择能力为准，不为凑方法数增补无价值用例。测试登记简化后，依靠实际发现与稳定产品 ID 保障覆盖，不再维护第二套全量方法计数权威。

原生测试回执分别记录 `preparation.status` 与 `responsibilities.test`：编译或夹具准备失败时，测试状态记为 `NOT_RUN`；已有的编译与源码检查证据可通过 `buildReceipt` 追溯。

原生 .NET 测试在 `--build-root` 下的 `test-win-x64` 槽中使用依赖共享运行时的 `win-x64` 输出。准备阶段只在槽内派生 RID 锁，保持原有依赖图不变，新增条目仅允许引用源码锁中相同版本与内容摘要的包。明确了夹具需求的精确方法按需合并测试程序集与夹具，组级选择则保留整组依赖。单次调用共享已核验的源码与二进制盘点，并在运行结束时复核活跃源码与测试二进制是否被篡改。

需要观测真实 Windows Job 边界的用例，须通过 `dotnet exec` 直接启动目标 SDK 的 `vstest.console.dll`，避免 SDK 命令转发器引入额外 Job；要求无外层 Job 的用例须在已确认无 Job 的进程中运行。

`tooling` 分组默认只跑自带夹具的用例，依赖外部夹具的方法会在 `deferredMethods` 中记为 `NOT_RUN`。原生安装器用例须通过完整 `--method` 显式选中，并设置 `NEXUS_INSTALLER_COMPILER` 指向锁定的 Inno 编译器。`test_installer_runtime.RuntimeTests.test_native_runtime` 另需通过 `NEXUS_INSTALLER_RUNTIME_RECEIPT` 指定两个微软运行库安装包的校验回执（`status=PASS_OFFICIAL_RUNTIME_HASHES`，且每条 `dependencies` 包含绝对 `path` 与 `sha256`）。准备阶段会对照仓库锁核验原文件：缺失输入记 `BLOCKED`，字节或回执不符记 `FAIL`。

发布来源与 PR 范围选择的工具测试位于 [test_release_sources.py](../../tests/tooling/test_release_sources.py) 与 [test_ci_plans.py](../../tests/tooling/test_ci_plans.py)。工作流结构检查依赖 [requirements.txt](../../tests/tooling/requirements.txt) 中的 `PyYAML`，运行时须从显式仓外 Python 依赖目录通过进程级 `PYTHONPATH` 注入。

Host 的 `ci_plan.py` 仅负责 `host_scope`；插件选择与 Publisher 保护向量归 Plugins 仓库的对应模块。共享发行与路径工具以本仓为唯一权威，通过 `python -B tooling/sync_shared_tooling.py --plugins-root <Plugins根>` 同步至 Plugins，追加 `--check` 可核对未同步差异。Plugins 的 `tooling/shared-tooling.json` 锁定来源提交与逐文件摘要，支持在独立控制 checkout 中直接校验，不读取浮动远端源码。

Web 端支持显式选择 suite（如 `automation`、`account-summary`、`history-formatting`），完整命令见[前端验证参考](frontend-testing.md)。请只选择与改动直接相关的 suite 或单场景，不默认运行全部控件、全部浏览器或全部 Host 场景。注意系统不存在 `nexus test --group web`，切勿虚构该命令。

契约/夹具、真实集成、原生产品与真实上游四类验证结果须分开记录：回环合成登录页通过并不证明官方网页登录可用，adapter 纯函数通过也不代表 Host 修复入口已接通。

### build

Host 构建若在 Web 前置步骤失败，构建回执标记为 `FAIL` 并保留该次 Web 回执或错误，原生编译状态则记为未执行。

当任务要求交付客户端或验收原生软件行为时，使用同一份冻结源码与当前实际输入执行发布与装配：

```powershell
python -B tooling/nexus.py product-publish --build-root $NexusBuildRoot --output 'C:\NexusWork\nexus-validation\product' --runtime-archive '<本机锁定 Electron ZIP 的绝对路径>' --profile test
python -B tooling/nexus.py product-assemble --publication-root '<本次实际 publicationRoot>' --output 'C:\NexusWork\nexus-validation\application' --bundle-root '<本次已验证插件 bundle 的绝对路径>'
```

构建本机完整验收软件时追加 `--acceptance`，并配合同源 SDK 构建的 Test 信任签名插件包；同时保留装配回执、候选包清单与实际运行结果，分别记录随包默认安装与额外安装的插件。

尖括号占位符必须替换为实际路径，`publicationRoot` 须从真实发布回执中读取，切勿猜测最新目录。完整产品交付需要构建真实软件，纯规则或纯文档改动不自动触发整套产品发布。Test 与 Production 结果分开记录：仅在触及权限清单、发行入口或对应交付任务时补跑生产范围，且绝不能借本地 Test 信任执行正式发布。

## 发布产物与工具链验证

先按[发布验收](../operations/release.md#发布验收)核对实际源码、装配与资产回执，再基于回执绑定的同源成品运行受影响边界的原生场景，并记录进程退出、运行时与应用归属：

| 改动范围 | 验证重点 |
|---|---|
| .NET SDK 选版、锁或测试启动 | 在隔离 SDK 根目录覆盖受支持的稳定功能带，依据选版回执核对编译、锁定还原以及普通和直启 VSTest；切换同一构建槽的 SDK 时检查编译复用，并比对派生锁的应用依赖 |
| Setup 运行时准入 | 在 Windows Sandbox 中分别验证：匹配运行时复用、Core 较新的兼容混装、Core 过旧时在写入前停止或补齐，以及干净环境下的在线校验、安装与启动 |
| Setup 载荷或安装事务 | 核对实际编译成品的共用载荷与包体积；按触及路径验证新装、保留数据后重装、运行中 Host 拒绝覆盖、跨卷同代覆盖、非法暂存、失败回滚与中断续做 |
| 更新窗口或卸载入口 | 从实际入口验证 Host 开启与关闭两种状态下的更新、下载取消与重试、升级重启和失败回滚；卸载则覆盖根目录与开始菜单入口、默认保留、取消、显式删除及中断续做 |

基础原资产检查入口如下，覆盖缺少运行时时的启动拒绝、已有运行时下的 Portable/Setup 启动、默认插件初始化，以及保留数据的原生卸载与重装；交互下载、同代覆盖与窗口交接需另取对应原生证据：

```text
python -B tooling/asset_qualification.py --assets-receipt <assets-receipt.json> --assembly-receipt <assembly.json> --output <仓外新目录> --dotnet-root <已安装的x64 .NET 10根目录>
```

手工启动原生场景时，请将进程级 `TEMP`、`TMP` 与 `DOTNET_BUNDLE_EXTRACT_BASE_DIR` 均指向仓外验收目录。

## 结果记录与停止条件

每项已选检查都须如实记录源码与输入身份、执行命令、退出码、实际覆盖范围、原始输出与结论。`PASS` 仅覆盖该检查实际执行的范围：`lint`、`typecheck` 或 `build` 成功并不等同于产品假设已通过验收。未执行项写 `NOT_RUN`，前置条件缺失写 `BLOCKED`；取消、缺报告、非预期跳过、零选择与超时一律不得记为 `PASS`。

遇到失败时保留原始记录，修复根因后仅复验失败项及其直接影响的依赖，输入未变的无关通过项不再重复运行。当目标产品假设已被最低有效证据覆盖时即停止可选验证，不追加“求安心”的冗余测试、长时压测或真实游戏运行。

由于源码快照包含 `docs/`，业务文档应尽量在编码阶段同步定稿，验证报告默认写入仓外。若验证完成后又单独润色文档，应单列 `docs-only delta` 并保留既有产物的冻结身份，不把旧回执冒充为新全树通过；纯文档修改不触发无理由的业务重跑，确需交付含新文档的产物时，再按需补建对应闭包并复用有效证据。

命令实现依据见 [nexus.py](../../tooling/nexus.py)、[build_product.py](../../tooling/build_product.py) 与 [web_build.py](../../tooling/web_build.py)。

## SDK 消费者与命名职责

SDK 独立消费者只负责编译真实的公开类型与调用，归入 `typecheck`；不做自造 DTO 往返测试或反射方法存在性断言。默认 SDK 打包入口会额外执行前端生命周期行为测试，`--compile-only` 则跳过该行为测试。回执中 `runtimeConsumers` 固定为 `NOT_RUN`，`lifecycle` 按实际执行记录，`validationMode` 记为 `compile-only` 或 `lifecycle`；包内容、来源与消费者使用的实际 SDK 身份仍完整核验。

命名、功能内聚与阅读成本的审查标准见[命名与文件组织](naming.md)。
