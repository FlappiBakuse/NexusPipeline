# 按范围验证 Web 与桌面

验证时机与总体范围选择遵循[统一验证规范](validation.md)，本页提供 Web 与桌面端各类验证入口的参数说明。

## 准备依赖与路径约束

先在仓外构建槽准备锁定工作区：

```powershell
python tooling/web_build.py --prepare-only --output <构建槽>
```

该模式仅冻结当前源码与原生 `package-lock.json`、准备依赖并写出 source/prepare 回执，不运行 Vite、`vue-tsc` 或 .NET。当锁文件未变时复用依赖，源码发生改动后须重新准备；完整的 Web 构建还会执行类型检查、AST 依赖边界校验与生产打包。

Web 构建中的 `frontend_theme.mjs` 会校验日志、配置与设置样式对 CSS 变量的消费情况；需要跨仓包含插件公共草稿样式时，可显式传入 `--plugins-root <Plugins根>`。合法变量定义来自生产 CSS、JS `setProperty` 以及具名公开 hook。

路径与隔离要求：

- 源码、依赖与输出参数均须使用显式绝对路径，且目录及其祖先路径不得经过符号链接或 junction。
- 构建槽、测试 runtime 与报告目录须与源码目录互不包含，报告目录必须为新建或空目录。
- 原生测试 runner 只复用带有当前源码根与构建槽归属记录的输出，拒绝写入来源不明的非空目录。
- 在其他盘符的干净 checkout 上沿用相同命令即可，准备回执中的逐文件摘要须与该 checkout 的原始字节完全一致。

## 响应式合同 suite

```text
node tooling/web_contracts.mjs --root <源码根> --modules <构建槽/web-workspace/apps/web/node_modules> --suite automation --suite execution-plan --output <报告目录>
```

- `--suite` 可重复传入，当前支持：`plugin-command`、`automation`、`account-summary`、`plugin-list`、`control-models`、`execution-plan`、`history-formatting`。
- 缺省为 `plugin-command`；传入未知或重复名称直接失败。
- 仅打包所选入口的实际依赖，使用真实 Vue reactive 与生产代码 owner。
- 每次执行均保留命令、suite、case、传递模块摘要与耗时；若中途失败，已登记但未执行的 case 不会标记为通过。这些轻量合同测试仍需配合改动对应的行为回归，不能替代完整领域覆盖。

## Node 行为场景

同一个 `web_contracts.mjs` 入口也可以直接按 `tests/frontend/*.test.cjs` 的文件名（去掉 `.test.cjs` 后缀）选择 Node suite，例如：

```text
node tooling/web_contracts.mjs --root <源码根> --modules <上述modules> --suite frontend-session --suite native-close --output <新空报告目录>
```

系统不再维护第二份方法数量清单。Node 场景在独立进程中执行，不启动真实 Electron，TypeScript 编译器来自显式传入的 `modules`，临时产物写入本次报告子目录。每个 suite 保留原生事件并在统一回执中记录实际结果：零测试、skip/todo、取消、超时或失败均拒绝 PASS。输入清单涵盖所选测试、Web/桌面源码范围、入口与依赖锁（用于固定输入身份，不代表全仓源码均被覆盖）。响应式 TypeScript suite 与 Node suite 可在同一次命令中合并指定，各自执行一次。

## 浏览器与成品场景

### Host 回归 Vitest

在仓外构建槽用 `web_build.py --prepare-only` 准备 Web 输入。将 `tests/frontend/script-project-editor.vitest.config.mts` 和 `tests/frontend/script-project-editor.test.ts` 复制到构建槽的 `web-workspace/tests/frontend`。在 `web-workspace` 安装以下测试依赖，设置 `NEXUS_TEST_BROWSER_EXE` 为测试浏览器的绝对路径，再执行 Vitest。

```text
npm install --no-save --package-lock=false --ignore-scripts vitest@5.1.2 @vitest/browser-playwright@5.1.2 vite@8.3.0 vue@3.5.42
node node_modules/vitest/vitest.mjs run --config tests/frontend/script-project-editor.vitest.config.mts
```

在同一 `web-workspace` 中运行 Host 控制面浏览器套件，覆盖脚本项目编辑、控制客户端、脚本设置、执行计划、通知、账号、历史和重启。复制上述脚本项目编辑测试文件和下列输入时，保留各文件的相对路径。

- `tests/frontend/` 下的 `host-control-browser.vitest.config.mts`、`control-client-and-script-settings.test.ts`、`execution-plan.test.ts`、`notification-account-history-and-restart.test.ts`、`notification-and-restart-browser-fixtures.mts`、`management-cards.test.ts`、`remote-session.test.ts`。远程会话用例覆盖令牌校验、登录后切页、凭据失效和 Host 换代。
- `apps/host/Control/Http/MaintenanceControl.cs`。通知与重启夹具从该文件读取生产重启观察 Worker，并在另一回环端口提供受控响应。

```text
node node_modules/vitest/vitest.mjs run --config tests/frontend/host-control-browser.vitest.config.mts
```

### 不兼容插件的冷启动与卸载

使用 `tooling/nexus.py test --group storage --method NexusPipeline.StorageTests.OfflineRemovalTests.ShowsAndRemovesTheIncompatiblePluginInEdge`，并提供 `--build-root` 与 `--output`。设置 `NEXUS_TEST_BROWSER_EXE`、`NEXUS_BROWSER_NODE`、`NEXUS_BROWSER_MODULES`、`NEXUS_PLUGIN_ISOLATION_BROWSER_SCRIPT` 和 `NEXUS_PLUGIN_ISOLATION_SCREENSHOTS` 的绝对路径。脚本入口为 `tests/integration/browser/plugin-isolation.mjs`，模块目录来自锁定的 `tests/browser-tools` 依赖。测试在独立 Test Host 内启动两个安装项，从详情卸载不兼容项，在截图目录记录 1280×800 截图和 `receipt.json`。

### 运行中心与实时日志

运行中心与实时日志场景基于真实的 `RunningExecution`、`LiveLogPanel` 及页面组件验证以下行为：

| 场景 | 可观察结果 |
|---|---|
| 启动布局 | 10 项任务启动后，两张卡片仍保持父级宽度，任务条在各自滚动区内展示；桌面与窄屏下操作均完整可达 |
| 调用计数 | 冻结 3 次调用时随真实 writer 依次显示 `1/3`、`2/3`、`3/3`，任务重试与恢复前的调用均计入总数 |
| 增量日志 | 完整接收 500 帧并合并刷新；切换身份、页面隐藏、离开视口或卸载时释放旧流，晚到回调仍归原订阅 |
| 依赖边界 | TS/Vue AST 门禁禁止面板直接导入应用 store、宽端口、原始 Control client 或日志服务值，仅允许日志类型与页面组装 |

`tests/integration/browser/shell-layout.mjs` 接收 Test Host、OwnedWriter、Edge、锁定的 Playwright 模块目录和输出目录五个绝对路径。在新建的 Test Host 实例中测试远程认证、桌面和窄屏底部浮层，再以 OwnedWriter 的 640×360 原生窗口测试抓帧、暂停、刷新与日志拖拽。输出目录保留五张截图和 `screenshots-receipt.json`，并记录故意触发的认证与画面就绪 HTTP 状态。

配置读取还须按[配置读取验收](../reference/configuration-storage.md#配置读取验收)核对，前端通过不能替代真实专项与原始配置字节的验收。

### 控件与受控 Host 浏览器入口

```text
node tooling/web_browser.mjs --root <源码根> --modules <上述modules> --browser <实际浏览器exe> --scenario controls --runtime <构建槽> --output <新空报告目录>
```

- **控件场景**：`controls` 覆盖真实控件、键盘、IME 与无障碍树（AX）夹具；`controls-painted` 覆盖绘制控件；`controls-help` 覆盖真实表单的占位符、帮助气泡、语言切换、真实鼠键操作、AX 描述与卸载清理，并保留独立回执。测试工具依赖仅来自 `tests/browser-tools/package.json` 及其原生锁文件，安装于 `runtime/browser-tools`，不会进入产品依赖。浏览器路径须显式指定，不扫描用户个人 profile 或接管已有窗口。
- **Host 场景**：支持 `host-automation`、`host-source`、`host-installed`、`host-checkin`、`host-activities`、`host-screenshot`、`host-plugin-list`，需额外传入 `--host-input <JSON>`，且仅连接操作者创建的隔离回环 Host。该 JSON 须包含：
  - `address`、`instanceId`、`fixtureRoot`、`tokenEnvironment`（仅填环境变量名，凭据值通过该环境变量传递）；
  - `productReceipt`（含 `path`、`sha256` 的同源成功构建回执）与 `pluginReceipts`（该场景真实插件回执数组）；
  - `context`：按场景提供夹具。 `automation` 提供 `queueId`，`source` 提供 `directory`，`host-installed` 提供含前端贡献的 `extensionId`，`host-screenshot` 提供两个原生抓帧用绑定及其期望尺寸。 `plugin-list` 提供 `uninstalledExtensionId` 与 `searches`，目录包含该未安装包和两个已安装包。
- Host 身份经 `capabilities` 核验，源码、候选与插件均按摘要绑定。`host-automation` 会通过真实编辑器连续保存同一队列两次；既有插件场景保持各自受控 I/O 与真实安装边界。直接运行 Storage 浏览器集成时，还需配置 `NEXUS_TEST_BROWSER_EXE`、当前 NODE/MODULES/SCRIPT 与原包输入。

### Storage 成品浏览器集成方法

以下三个原生方法均通过 `python tooling/nexus.py test --group storage --method <方法> --build-root <构建槽> --output <报告根>` 执行，共用普通权限的完整 Test 装配目录（`NEXUS_ACCEPTANCE_APPLICATION`，由 `product-publish --profile test` 构建）、`NEXUS_BROWSER_NODE`、`NEXUS_BROWSER_MODULES` 及浏览器路径：

- **账号摘要（`NexusPipeline.StorageTests.AccountBrowserTests.OpensWorstHistory`）**：配合 `NEXUS_ACCOUNT_SUMMARY_BROWSER_SCRIPT`（指向 `tests/integration/browser/account-summary-module.mjs`）、`NEXUS_PACKAGED_EXTENSION_ROOT` 与 `NEXUS_FORMAL_EMULATOR_PACKAGE_RECEIPT`。安装受控纯数据 adapter 并执行隔离任务生成旧失败/新成功记录，验证账号汇总、活动、定时、鼠键跳转历史、取消恢复与卸载后的冻结译文，不连接游戏或真实账号。
- **未知任务（`NexusPipeline.StorageTests.UnknownBrowserTests.PreservesUnknownTasks`）**：配合 `NEXUS_FORMAL_BAAH_PACKAGE_RECEIPT` 与 `NEXUS_UNKNOWN_TASK_BROWSER_SCRIPT`（指向 `tests/integration/browser/unknown-task-module.mjs`）。验证未知任务开关、受控执行、已知失败任务的安全重试、原文件字节保全与卸载后的冻结译文。
- **八专项冻结标题（`NexusPipeline.StorageTests.SpecializedLocaleTests.PreservesFrozenTitles`）**：先由 Plugins 的 `node tests/specialized/locale-fixtures.mjs <源码绝对路径> <仓外目录>` 生成合成配置，再传入 `NEXUS_SPECIALIZED_LOCALE_FIXTURES`（指向 `fixtures.json`）、`NEXUS_PACKAGED_SET`（八个原包正式收据集合）与 `NEXUS_SPECIALIZED_LOCALE_BROWSER_SCRIPT`（指向 `tests/integration/browser/specialized-locale-module.mjs`）。核对原包 adapter 摘要、受控程序执行、配置原字节恢复及卸载后的中英文历史，保留自定义与未知任务标题，不启动游戏或真实上游。

### 桌面夹具与失败口径

`desktop-native` 与 `desktop-browser` 使用 `desktop-bundle` 生成的实际 Electron 夹具：`--runtime` 指向该 bundle 目录，`--browser` 必须为该 bundle 内的 `NexusPipeline.Desktop.exe`。其中的 HTTP 与菜单均为夹具模拟，完整 Host 桌面仍需另行验收；纯窗口位置逻辑测试无需 Electron。

任何场景出现零 case、缺报告、崩溃、超时、非零退出或源码变更均直接判失败且不自动重试，首个失败保留原始日志。系统没有 `web` 或 `e2e` 测试分组，请勿写成 `nexus test --group web`。完成定向回归后，仍需在同源完整软件上执行原生 DPI、多屏、恢复、真实上游与人工视觉验收。

## 设置双客户端与截图验收

在已构建的 Test Host 上运行以下入口，使用独立临时 runtime，不操作交付实例。

```powershell
node tests/frontend/settings-clients-browser.mjs <TestHost绝对路径> <包含playwright-core的node_modules> <Edge绝对路径> <新报告目录>
```

用例在四种视口采集已保存、已生效、阻止、授权前预览、折叠、关闭和端口模式等状态。画面使用模拟诊断，只验证修复弹窗及取消，不提交 Windows 授权。双客户端部分使用同一个隔离宿主和两个独立浏览器上下文，模拟移动端首次令牌挑战，核对分类与主题不产生宿主偏好写入、MCP 保存后两端各自的提醒、末项滚动避让以及同端口服务重启后两端各自的设置分类。独立核验实际局域网访问时仍需使用另一台设备。
