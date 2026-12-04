# 发布检查与源码来源

## PR 生产检查

`Host / 构建检查` 是 `main` 分支 PR 的固定检查（单 job、10 分钟超时、仅 `contents:read` 权限）。工作流固定 base、head 与实际 checkout，根据完整 PR 差异计算生产编译闭包，不运行项目测试：

- 纯文档或纯本机测试改动会直接通过检查，空生产闭包不启动编译器。
- 未知共享输入会扩大到 Host、Maintenance、Web、桌面模块及两个默认插件；SDK 或契约改动会覆盖真实预装消费方。
- Host 编译隐含当前 Web 产物；桌面应用由锁定的官方 `@electron/asar` 打包器与原生 npm 锁生成 `resources/app.asar`，不用语法检查替代真实生产装配。装配器、桌面维护测试与原生浏览器 runner 共用有界归档校验，核对全部成员、SHA-256 完整性与当前源码；构建依赖与原始生产记录保留在显式仓外工作区。
- 需要预装插件时，先一次解析官方 Plugins `develop` 的完整 SHA，后续全程消费该固定 checkout。SDK 基于本次 Host 源码通过 `sdk-packages --compile-only` 构建（独立消费者只编译不跑测试，回执中 `runtimeConsumers` 与 `lifecycle` 标 `NOT_RUN`；默认 SDK 入口才追加前端生命周期行为测试）。插件在仓外隔离 checkout 导入该 SDK，再调用现役前后端构建与打包脚本，两个原始 checkout 始终保持干净。
- PR 构建产物与生产编译不具备正式候选或发布资格。插件 PR 另行保护 `canonical catalog`、根投影、发行 state 与 `packages`，两仓入口都会重算完整差异并拒绝手工修改生成物。

工作流命令：

```text
python -B tooling/ci_check.py plan --base <完整baseSHA> --head <完整headSHA> --checkout <实际checkoutSHA> --report <仓外plan.json>
python -B tooling/ci_check.py run --plan <plan.json> --partner-root <固定Plugins checkout> --output <新仓外目录>
```

不需要对端仓库时可省略 `--partner-root`。`plan` 会输出实际所需的工具链，工作流仅准备必要组件。网络输入严格使用仓内锁定的 Electron 与插件原生依赖版本和摘要，缺失或不一致即失败。报告完整记录两仓来源、选定闭包、执行命令、退出码、耗时与原生日志。

针对未提交的本地工作树，只能生成离线计划：

```text
python -B tooling/ci_check.py plan --local --partner-root <Plugins源码根> --report <新仓外plan.json>
```

该计划标为 `local-uncommitted`，不可传给 PR 的 `run` 入口；日常本地编译请继续使用开发命令。

## 原字节来源

默认的 `snapshot` 与本地构建记录 `sourceMode=local-uncommitted`、commit/tree 为 `null`，并保存逐文件摘要。即便工作树本身干净，也不会因为环境变量、run ID 或手填 SHA 而升级为其他来源身份；`hasUncommittedChanges` 单独反映工作树状态。

显式固定 Git 导出命令：

```text
python -B tooling/nexus.py snapshot --git-commit <完整HEAD SHA> --output <新仓外目录>
```

该入口会核对 HEAD 精确一致、tracked 与 untracked 工作树完全干净、文件成员集合一致，逐文件比对 Git blob 与导出原始字节，拒绝符号链接、子模块及检出时的换行转换，并在导出结束时复核来源。全部通过后才记录真实的 commit/tree 与 `sourceMode=git-commit`。Windows 导出清单常规文件模式统一记为 `100644`，Git tree 身份则保留仓库实际模式。若复用已有导出执行普通本地构建，会重新生成本地身份，Git commit/tree 不随槽位继承。

Git 导出仅证明源码固定；正式发布 writer 还必须向 GitHub 服务端核对 run、attempt、job、artifact、tag 与字节事实。当前 PR 报告始终 `publishable=false`，不可作为 `publish-only` 输入。

## 原候选校验与 Host writer

`.github/workflows/release.yml` 从官方 `main` 手动触发。候选构建先固定 Host 与 Plugins `main` 的完整 SHA，由 `release_build.py` 依次执行生产构建、插件打包、签名商店生成、桌面装配与三资产打包，最后上传唯一原候选。候选环境注入 `NEXUS_SIGNING_KEY`、`NEXUS_SIGNING_KEY_ID`、`NEXUS_METADATA_ROOT` 与 `NEXUS_ARTIFACT_ROOT`；签名公钥、来源根与通道序号须与源码内的 production 信任一致，私钥仅暂存于受控临时文件并在结束后删除。签名商店生成器通过 `--distribution-catalog` 逐包核对已发布摘要、版本、manifest 与本地化内容后再投影发行日期。

- **创建纯数据候选**：`tooling/release_check.py host-candidate` 基于生产 assets receipt 核对装配源码摘要及两仓干净 Git 原字节来源，输出 `CANDIDATE_CREATED_NOT_QUALIFIED`（环境变量中的 run ID 不授予发布资格）。参数包括 `--source-root`、`--source-commit`、`--partner-root`、`--partner-commit`、`--assets-receipt` 及新建仓外 `--output`。
- **服务端只读核验**：`tooling/release_check.py publish-only --kind host --run-id <原run> --writer-id <当前run> --artifact-id <原artifact> --output <新仓外目录>` 默认仅做校验：向 GitHub 查询官方工作流、原 attempt 的成功 job、artifact 归属/时间/摘要以及两仓 commit/tree 与受保护分支可达性，下载原 artifact 后核对完整清单。同一次 run 不能同时充当原候选与 writer，Test 或本地来源直接拒绝。
- **显式发布（`--publish`）**：额外要求当前 writer 的服务端身份与 `main` 控制 checkout 原字节一致；Host tag 须已指向候选源码，且 0.18 更新屏障须先从官方 `main` 固定 SHA 回读。同 tag 下同名异字节、重名、多余或缺失资产一律拒绝；每个资产均核对服务端 ID、`uploaded`、长度与摘要并下载回读，整组复核无误后才公开 Release。writer 全程不调用编译器或打包器。

生产信任尚未配置时状态保持 `PENDING`。完整资产验收要求见[发布验收](#发布验收)。提交、推送、PR、tag、`workflow_dispatch` 与正式发布均须分别获得维护者授权。

## 旧客户端发现

`metadata/updates/legacy-policy.json` 是历史更新屏障的权威文件，仓库根目录的 `update-policy.json` 为其逐字节投影。`tooling/legacy_updates.py check --base origin/main` 负责校验历史前缀、旧发现 JSON、`metadata/updates/v1/channels.json` 中的 0.18 发现目标、0.18 屏障与新安装说明，相关改动会自动纳入 Host PR 检查。正式发布前还须核对官方合入、固定地址回读及真实 0.17.6 客户端行为。0.17 升级至 0.18 须使用独立目录与实例，保留旧版本及数据；详见[安装与启动](../user/install.md)。

## 插件目录元数据

各插件的 i18n 词典会投影到 manifest 元数据中，签名 catalog 与 Host 插件列表消费同一套文本和语言集合。正式 catalog 的日期取自真实发行事实，尚无发行日期时保留空值。详见[插件列表时间](../reference/extensions.md#插件列表时间)。

## 单文件发布

`product-publish` 生成 `win-x64` 框架依赖单文件：Host 与 Launcher 启用 ReadyToRun，更新窗口、安装 worker 与卸载入口使用普通 IL；所有角色均关闭裁剪，原生依赖由 .NET 单文件提取机制加载。

- **权限清单**：正式版 Host、Launcher 与更新窗口使用 `requireAdministrator`；本机完整验收使用 `product-publish --profile test --acceptance`，上述三个入口同样请求管理员权限，但沿用 Test Host 的本机签名信任（发布与装配回执会如实记录验收用途与权限级别）。普通 Test 发布、安装 worker 与卸载入口使用 `asInvoker`。
- **运行时要求**：Host 依赖 .NET 10 Core 与 ASP.NET Core x64 共享框架，更新窗口依赖 .NET 10 Core x64。
- **产物校验**：发布脚本会直接读取单文件 bundle 校验框架声明、SDK 原字节、独立入口成员与未压缩 bundle 6.0 结构，并记录实际解析到的 .NET 10.0 稳定 SDK。更新准入直接检查 Host 与更新窗口的托管 profile、Host 的 SDK 身份及窗口绑定的 Host 摘要；`production` 只接受 `production` 入口。参考[.NET SDK 与依赖锁](../reference/commands.md#工具链与依赖锁)与 [.NET 单文件部署](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview)。

## 公开应用与更新包

装配根目录直接包含 `NexusPipeline.exe`、`NexusPipeline.update.exe`、`README.md`、`resources/desktop` 与 `resources/payload-manifest.json`（内部程序集身份仍为 Host 与 Maintenance）。默认插件作为一次性初始化输入单独登记在装配回执的 `initialExtensions` 中，不计入应用文件清单：Portable 将签名目录、选择清单与两个默认插件包放入 `package-info/initial-extensions`，Setup 则将其封装在安装器内部并于安装时释放到临时区；初始化成功后自动清理，更新包不携带这些材料。运行期唯一插件加载目录为 `runtime/extensions`。无参数启动默认使用装配根下的 `runtime`；本机装配回执与用户数据留在本机，不打入公开 ZIP。

- **公开清单与桌面归档**：公开清单采用 `schemaVersion=1`、`installationGeneration=g0180`，条目记录 `path`、`sizeBytes`、`sha256` 与 `kind`。桌面清单绑定 ASAR、包锁与官方 Electron 归档，运行时裁剪保留 `en-US` 与 `zh-CN` 两个 locale 并校验全部选中文件摘要。桌面 ASAR 独占工作槽按锁文件、平台、Node/npm 身份与安装树内容复用依赖；桌面源码或打包器变化时重新打包，消费前逐字节核对 ASAR 成员。生产源码记录真实 Git commit/tree；本地未提交 Test 清单保留 `null`，生产入口直接拒绝此类身份。SDK、`profile` 与 `storeBinding` 均取自受信准备上下文并核对程序托管身份。
- **更新配方**：Portable 与 Update 包均携带 `package-info/recipe.json` 及中英文说明。配方 `schemaVersion=1` 要求包含、复用、删除三类文件集合互斥且精确覆盖目标清单，元数据不落入应用文件树。首个 0.18 发行使用完整包；后续同代增量更新绑定原 manifest、官方 release/asset ID 与包摘要，复用文件取自已校验的原应用，遇到缺失、替换、未知文件或基线不符即拒绝。

## Setup 打包

`product_assets.py` 基于同一份装配回执生成 Portable、Setup 与 Update 三份资产：Setup 与 Portable 的共同应用文件及载荷清单逐字节一致，安装 worker、目标清单与公开卸载入口则由 Setup 单独封装（卸载入口绑定同次发布的 worker 摘要）。

新装与保留数据后重装的 Inno 目标为 `{app}`，同代覆盖的暂存目标为 `{tmp}\nexus-transition-payload`。两条分支引用同一份 `Source`，由 `MergeDuplicateFiles=yes` 保证每个共同文件只在安装包内保存一份物理载荷。0.18.0 候选验收要求 Setup 体积不超过 145 MiB。详见[安装与维护生命周期](installation.md)。

打包器直接从本次产出的五个单文件读取真实框架声明，核对 `Microsoft.NETCore.App` 与 `Microsoft.AspNetCore.App` 的最低版本要求；`tooling/runtime-dependencies.json` 锁定官方 x64 下载包的 URL、长度与摘要（依据[微软 .NET 10 发行元数据](https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json)）。

## 发布验收

正式发布须完整核对同源三资产的清单、原字节、成品实机运行证据及对应的 `stable` / `preview` 通道。Test 资产的运行结果按实际源码与包摘要记录；正式候选须具备生产信任与 GitHub 服务端来源证明。验证入口见[发布产物与工具链验证](../development/validation.md#发布产物与工具链验证)。
