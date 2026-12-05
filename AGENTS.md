# NexusPipeline Agent 指令

本仓负责维护 Host、Web、Windows 桌面端、维护入口以及插件公共 SDK。接到任务后，先读清需求，再按[任务地图](docs/agents/README.md)查找对应领域文档和直接调用方；各主题的唯一维护位置见[文档导航](docs/README.md)。

## 开工与边界

- 开工前先核对当前分支、HEAD、工作树、暂存区与远端状态。保护已有改动；遇到来源不明的改动时，只暂停依赖它的操作。
- 本机开发遵守适用的 Workspace 规则。
- `next` 是长期开发分支，`main` 是受保护的正式发布分支。日常开发、提交与推送一律面向 `next`。提交、推送、PR、tag、合并与发布按当前对话授权执行。
- **禁止合并大提交。** 严禁将独立功能、重构、治理或构建提速任务合为一次提交。每次提交前先按功能边界列清单拆批，每批同时包含自洽的源码、测试与文档。逐批执行 `git add`，用 `git diff --cached --stat` 核对范围，用 `python -B tooling/version_guard.py --mode staged` 验证，然后单独 `git commit`。全部批次用 `git log` 核对后再统一 `git push`。
- 严禁执行 `reset`、`clean`、自动 `stash`、`force push`，也不得覆盖来源不明的用户内容。涉及真实账号发送、游戏或脚本执行、生产数据变更的操作，均须获得对应授权。
- 仅在模块确有独立规则时才新增子目录 `AGENTS.md`。Codex 会沿工作路径合并指令，同目录优先加载 `AGENTS.override.md`，更深层规则会在其适用范围内覆盖冲突项；详见[官方说明](https://learn.chatgpt.com/docs/agent-configuration/agents-md)。

## 模块导航

| 模块 | 代码路径 | 首读文档 |
|---|---|---|
| 领域规则与 ports | `src/core` | [架构](docs/architecture/overview.md) |
| 共享 SQLite、文件与恢复内核 | `src/platform/Storage/{Sqlite,Files,Recovery}` | [用例归属](docs/architecture/storage-owners.md)、[存储](docs/reference/storage.md) |
| 领域编排、持久化与副作用 | `src/platform/<Domain>` | [用例归属](docs/architecture/storage-owners.md) |
| 组合根、HTTP、CLI、MCP | `apps/host` | [控制面](docs/reference/control-http.md) |
| Web / Electron | `apps/web`、`apps/desktop` | [前端](docs/architecture/frontend.md)、[桌面启动](docs/architecture/desktop-startup.md) |
| 安装、更新与卸载 | `apps/installer`、`apps/maintenance`、`apps/uninstaller` | [维护生命周期](docs/operations/installation.md) |
| 公共契约与 SDK | `contracts`、`sdk` | [SDK](docs/reference/sdk.md) |

## 必须保持

- **性能优先与必要校验**：所有业务代码以性能为最优先（低配机友好、零干扰游戏与脚本运行），只在绝对必要的外部与安全边界做一次有界强类型校验，内部热路径默认信任，严禁银行级过度防御（多库 super-journal、碎片物理 journal、运行期 `.exe` SHA-256、多遍全树哈希、逐文件 `WriteThrough`、内部 Schema 求值、高频忙等轮询与只读资源树搬运）；完整规范、六条底线与反模式见[编码规范](docs/development/coding-standards.md)。
- **单一业务归属**：每项业务事实只由唯一 owner 维护。Core 不依赖 Host、Platform、SDK wire DTO、数据库或 UI；Platform 负责实现 ports；Host 负责组合服务与入口。
- **同源与边界严格校验**：Test 与 Production 共用业务和 HTTP 实现；Web、CLI、MCP 共用同一套用例与权限策略。外部输入与用户手改文件在边界按当前格式严格校验；遇到未知字节时保留原内容并拒绝，不补建空库，也不回退旧协议。
- **恢复与副作用安全**：执行恢复或配置还原前，必须先核验旧 writer 已完整停止，并核对资源与实例身份；面对未知的外部副作用只能只读核对，禁止自动重放。
- **身份与来源隔离**：普通重试、冷恢复后继与原操作查询各自保持独立身份；配置来源、调用输入、活动输出与长期发布分开管理。
- **秘密边界**：秘密仅能经专用能力与内存保护区处理，不得写入普通 DTO、普通草稿、浏览器存储、日志或回执。`keep`、`set`、`clear` 必须通过明确意图表达。
- **文本与代码组织**：手写文本统一使用 UTF-8 编码与 LF 换行。按功能、资源生命周期和契约组织文件，使用能清晰表达职责的命名。单个生产源码文件最多 800 个物理行，控制流最多嵌套 4 层（线性 `else if` 链计 1 层）。优先保留高内聚，减少不足 40 个有效行且无独立边界的文件。仅在函数超过 200 行，或超过 100 行且嵌套超过 4 层时审查拆分；详见[命名与文件组织](docs/development/naming.md)。
- **生成物与路径隔离**：所有生成文件统一通过权威生成器更新，禁止手填指纹、SDK 身份或 PASS。依赖、构建、测试实例和报告均写入显式仓外根目录；本机临时材料放入 Temp。
- **删除前核对**：删除代码前必须核对符号引用、全部编译上下文及[加载入口](docs/architecture/overview.md#从运行入口定位)；公开 SDK、序列化类型、原生 ABI 与动态注册入口须有独立的保留或删除依据。

## 实现与验证

- 未发布迭代原地维护当前实现和测试，禁止递增内部版本或保留旧格式兼容与 fallback。运行版本守卫 `python -B tooling/nexus.py check --scope versions`。守卫报错须暂停版本变更，向用户说明位点、理由和影响，取得明确授权后再决定后续操作。

- 按 [CONTRIBUTING](CONTRIBUTING.md) 集中完成选定代码、必要断言与文档修改，再合并执行去重的定向验证；遇到失败时只补修并复验受影响项。
- 文本与源码规则检查：`python -B tooling/nexus.py check --scope source`。统一 Lint 入口为 `python -B tooling/nexus.py check --scope lint`；涉及契约改动时追加 `check --scope contracts`。
- C# 定向编译示例：`python -B tooling/nexus.py build --profile test --project NexusPipeline.Core --output <仓外构建槽>`。
- 产品假设验证按[验证规范](docs/development/validation.md)选择当前有效的 group/method；Web 验证参数见[前端验证](docs/development/frontend-testing.md)。文档修改须检查链接与路径，并运行 `git diff --check`。
- `PASS`、`FAIL`、`NOT_RUN`、`BLOCKED` 须按实际执行范围如实记录。未提交输入记为 `local-uncommitted`，commit/tree 填 `null`；原有产物保留其冻结身份。
- 原生功能交付必须产出可运行的真实软件；纯文档修改只跑适用的文档检查。版本选择服从当前目标，不因修复或重建重复提升版本号。

## 文档联动

修改公共接口时核对对应参考文档与生成物；调整模块边界时更新架构文档；变更构建或验证方式时同步开发指南；涉及安装与发布时更新运维文档。影响长期架构或信任边界的取舍记录为 ADR，并保留可核对的背景依据。用户可见行为变化时只更新对应用户操作步骤；仓库文档仅保留项目已实现的内容。新增文档的归属与维护要求见[文档维护](docs/README.md#维护规则)。
