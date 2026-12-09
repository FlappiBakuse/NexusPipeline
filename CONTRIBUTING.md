# 贡献指南

首次参与开发请先阅读[开发环境与首次运行](docs/getting-started/development.md)，并按[文档导航](docs/README.md)查找目标主题；使用 AI Agent 时须同步遵守 [AGENTS](AGENTS.md)。

## 开发流程

同时构建 Host 与官方插件时，使用 [构建协调器](tooling/orchestrate_build.py)。`--mode dev` 按当前双仓改动选择闭包，`--mode acceptance` 生成完整的 test 验收应用，`--mode release` 使用固定双仓提交和正式签名配置。`--output` 与 `--slot-root` 分别指定仓外报告和复用工作区，`--jobs` 控制发布和插件节点并行度，默认 2。`--check` 追加源码与契约检查。

1. **核对仓库状态**：检查 HEAD、分支、工作树、暂存区和最新远端引用，确认已有改动的归属并保留原内容。本机开发在 `next` 分支进行；分支未同步时先妥善保全，再正常快进或按需合并。
2. **明确范围与预期**：开工前确认任务目标、业务 owner、允许修改的文件范围和可观察的完成条件。预期行为由当前代码、schema 与已确认需求共同决定；需要对比历史行为时，先固定参考提交。
3. **集中完成改动**：一次性完成选定范围内的实现、产品假设断言和对应文档。涉及跨仓 SDK 变更时，先在权威侧完成契约定义与 SDK 刷新，再按依赖顺序更新消费者锁与实际消费者输入。
4. **合并执行验证**：所有选定手写改动就绪后，按[验证规范](docs/development/validation.md)合并最低有效层的检查。同一份 SDK、编译闭包与场景只跑一次，并按 `lint`、`typecheck`、`test`、`build` 分项记录结果。
5. **定点修复与复验**：遇到失败时保留原始记录，修复直接原因，并只复验受影响项；输入未变的无关通过项直接复用。
6. **清晰交付**：汇报实际改动、执行的命令与退出码、源码与产物身份、未运行项以及阻塞原因。若验证后又单独修改了文档，应单列 `docs-only delta`，并保留原有产物的冻结身份。

在准备与实现阶段，以阅读、编辑和静态差异自查为主，不在统一验证前逐文件反复执行全套检查。遇到排查类任务，先补齐最小观测手段，再根据实际观测结果做局部修改。

## 工程要求

未发布迭代原地更新当前实现和测试，保持首版标识，禁止兼容分支或 fallback。使用 `python -B tooling/nexus.py check --scope versions` 检查工作树，部分暂存时使用 `python -B tooling/version_guard.py --mode staged` 核对索引。守卫报错后暂停版本变更，向用户说明位点、变更原因和影响范围，取得明确授权后再决定后续操作。

本地经维护者批准调整版本声明清单时，可将精确批准记录放在仓外，通过 `--approval` 或进程变量 `NEXUS_VERSION_GUARD_APPROVAL` 传入。记录使用 `repository`、`baseCommit` 和 `files`，绑定当前 HEAD 与 `tooling/version-policy.json` 的 SHA-256。工作树模式读取磁盘文件，暂存模式和提交钩子读取 Git 索引。两种模式均继续校验版本值及仍存在的原有声明。

插件仓策略可启用 `extensionDiscovery`，从 `plugins/managed` 和 `plugins/specialized` 的直接子目录读取 `extension.json`。用 `extensionDiscovery.sharedDirectories` 登记共享目录的仓内相对路径。托管插件根目录提供一个有精确 SDK 版本引用的入口项目，`worker/` 中的项目保持同一包版本，其直接 SDK 引用也必须使用精确版本。

`main` 和 `next` 的 PR 使用目标分支已纳入的守卫与策略。基线纳入后，以目标分支运行的 `pull_request_target` 版本守卫检查工作流自身的改动，普通 PR 事件继续运行构建检查。首次纳管可由维护者直合可信基线，或在仓库变量 `VERSION_GUARD_APPROVAL` 提供一次性批准。首次批准在下述字段外增加 `bootstrap: true`，精确绑定 `base`、`head`、`target` 与所有变更的受保护路径。守卫完整检查 PR 与合并树，合入后移除该变量。后续策略、共享守卫或 `.github/workflows/ci.yml` 变更须由维护者在 GitHub 仓库变量 `VERSION_GUARD_APPROVAL` 中提供 JSON 授权记录，本地复验可通过 `--approval` 指向仓外同格式文件。记录包含 `repository`、`base`、`head`、`target`、`paths`、`approver` 和 `reason`，绑定当前 PR 的基线、提交、目标树和全部变更的受保护路径。

所有业务代码必须遵守[性能优先编码与校验边界规范](docs/development/coding-standards.md)，以性能为最优先并只在绝对必要边界加入校验，避免银行级过度防御。模块边界见[系统架构](docs/architecture/overview.md)，用例归属见 [Storage owner](docs/architecture/storage-owners.md)，文件职责、命名与阅读成本见[命名与文件组织](docs/development/naming.md)。代码注释重点解释不易从代码本身看出的原因；长期文档只描述最终行为与依然有效的设计背景。

依赖、缓存、构建、测试实例与报告均须使用显式仓外路径，避免与用户数据或测试夹具混放。生成物统一由当前生成器产出；日常开发直接使用仓内依赖锁，仅在明确的依赖更新任务中才执行[锁更新命令](docs/reference/commands.md#工具链与依赖锁)。

## 分支、提交与 PR

`next` 是长期开发分支，`main` 是受保护的正式发布分支。日常开发、提交与推送一律面向 `next`。提交、推送、PR、tag、合并与发布按当前对话授权执行。

**禁止合并大提交。** 严禁将独立功能、重构、治理或构建提速任务合为一次提交。每次提交前先按功能边界列清单拆批，每批同时包含自洽的源码、测试与文档。逐批执行 `git add`，用 `git diff --cached --stat` 核对范围，用 `python -B tooling/version_guard.py --mode staged` 验证，然后单独 `git commit`。全部批次用 `git log` 核对后再统一 `git push`。

`main` 分支的 PR 检查入口为 [ci.yml](.github/workflows/ci.yml)，它会按完整差异计算生产编译闭包；文档改动会保留检查结果，项目测试则单独执行。PR 说明应写清最终问题、实际行为与验证结果；候选构建、tag 与正式发布流程见[发行流程](docs/operations/release.md)。

## 文档贡献

只更新行为实际影响到的文档页面。新增内容前先查阅[主题与权威来源](docs/README.md#主题与权威来源)，优先归入现有主题或补充相对链接；文档放置规则、ADR 记录条件与自动生成边界见[维护规则](docs/README.md#维护规则)。

纯文档修改须核对相对链接、标题锚点、代码路径与命令参数，然后运行：

```powershell
python -B tooling/nexus.py check --scope source
git diff --check
```

本仓未配置独立的 Markdown lint 或链接检查 CLI：`source` 检查负责文本编码、命名与生成一致性，链接和锚点则按文件存在性与 GitHub 标题规则核对。纯文档修改无需安装依赖或构建客户端。
