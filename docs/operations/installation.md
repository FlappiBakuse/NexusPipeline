# Windows 安装与维护生命周期

Inno Setup 负责 Setup 安装包的先决条件检查、原生安装登记与卸载交互；`apps/installer` 中的 worker 调用 Platform Installation 层处理应用载荷、实例归属与恢复事务；Host 自身负责签名更新的事务编排与重启交接。详见[发布成品](release.md#setup-打包)与[验证入口](../development/validation.md#发布产物与工具链验证)。

## Setup 的运行时准入

Setup 在调用安装 worker 或写入应用文件前，先从 x64 注册位置或标准目录检查系统共享框架：读取目标 ASP.NET Core `runtimeconfig` 中声明的 Core 补丁下限，并在同一安装根核验框架组合。若已满足则直接复用；补齐安装后会重新核验组合；若所需补丁版本高于安装包内锁定的官方运行库，则提示确切下限并停止准备。

交互式安装会在用户确认后从锁定的官方地址下载运行库，并校验 SHA-256 与微软代码签名（签名校验器显式加载 Windows PowerShell 自带的安全模块）。静默安装遇到缺失、取消、校验失败或安装失败时，均在写入应用前停止；运行库安装程序返回 `3010` 时要求重启系统后再重试。卸载 NexusPipeline 时不会移除系统共享运行时。实现见 [installer-runtime.iss](../../tooling/installer-runtime.iss)。

## 新装与保留数据后重装

- `check-new` 只接受空目标目录；`check-install` 接受空目录或已通过只读数据库与恢复准入的保留实例；若目标是活动中的同代安装，则转入同代覆盖事务。
- 写入前先取得原生启动门禁。worker 校验固定摘要的目标清单，冻结目标文件集、实际父 Setup 进程、writer、目录物理身份与原生登记。
- `register` 核对完整应用文件、实际 bundle/profile、卸载登记与 runtime，再发布安装归属与私有 worker。保留实例的重装会沿用原有的安装 ID、创建时间、runtime ID 与目录身份。
- 新装初始化 JSON 配置目录和 WAL 状态库。保留数据后重装沿用原有 WAL 状态库、配置、实例 ID 与凭据密文。
- 中断后的部分发布只续接已记录的对象与注册表值，旧归属在提交完成前始终保全；`cancel-prepared` 仅清理仍符合原证据且尚未写入应用文件的检查点。首次捕获快捷方式时通过 Windows Shell Link 只读核对目标路径、空参数、摘要与对象身份，续做时复核原字节、文件与父目录身份。Test 入口与 Setup 共用显式夹具、隔离注册表与快捷方式目录。
- 新装 `register` 通过 `--initial-extensions` 接收安装器临时区里的随附插件，在原 Setup 与实例租约内完成默认插件初始化后再发布安装归属。初始化原包先按摘要进入内容存储，因此中断恢复不依赖安装临时目录继续存在；保留已有实例的重装不会重新初始化默认插件。

## 同代覆盖与中断恢复

覆盖准备阶段在启动门禁、实例独占与原应用只读租约内，核对原清单、程序 profile、物理身份、原生登记及完整恢复准入。事务同时冻结原安装与完整目标，重入时复核两者及 worker 原字节。保全前会核查暂存卷与安装卷的可用空间：同卷预留两份展开载荷空间，跨卷各预留一份。

具体交换流程：

1. 将原应用的两个入口（`NexusPipeline.exe`、`NexusPipeline.update.exe`）、`README.md` 与 `resources` 保全至同一安装根内的事务目录，保持文件与目录的物理身份不变。
2. 原生 Setup 将新载荷写入与本次 worker 同级的暂存树。
3. worker 在源只读租约内按冻结清单核对成员、摘要、大小、profile 与物理对象，再逐文件复制到安装卷、落盘复核并冻结目标。
4. 事务交换四个应用根条目并发布新的安装登记，同时复用原有的 `runtime`、快捷方式与配对的卸载引擎。

Setup 在目的地检查前会先尝试恢复未完事务：恢复者取得安装门禁，核对原 worker、旧 Setup、全部 writer 的停止证据与 runtime 准入。未提交事务按已知移动前缀还原原应用与登记；已观察到提交的事务仅核验目标并续做清理。若旧进程仍存活、身份或来源不匹配或出现未知对象，则完整保留检查点与现场。

## 更新窗口与 Host 交接

无参数打开 `NexusPipeline.update.exe` 会展示当前版本，并提供检查、下载进度、取消及应用并重启操作；窗口严格绑定同源 Host 的发布摘要。若 Host 已停止，则由已核验的 Host 映像组合受限维护会话。取消下载会等待本次暂存清理完毕。

交互应用更新时，窗口先等待自身退出，再从签名候选暂存已核验的 Host 映像并以 `maintenance-apply` 接管事务（Job、writer 与管道均绑定到该进程）。交换文件前会核验旧 Host 及所有 writer 的停止证据；更新保持安装根物理身份不变，仅交换两个入口、`README.md` 与 `resources`，保留 `runtime`、已安装插件及根目录下的其他材料。

维护助手拒绝交接时返回对应阶段的非零退出码（等待旧 Host 停止超时返回 `13`）。助手退出时由 Windows 回收其持有的 Job 句柄，确保 `KILL_ON_JOB_CLOSE` 生效并保留进程退出码。确认旧进程退出后，维护助手先释放旧 Host 的映像验证租约再切换目录。启动交接在 WAL 状态库的同一只读快照中核对运行与系统登记。

对于已安装版，更新准备阶段会冻结安装归属、原生登记与文件身份；新 Host 通过启动交接后，提交回执冻结新归属，再发布清单摘要、版本号与原生登记。Portable 更新仅发布应用载荷。已记录提交的事务按冻结对象续做；新版本启动失败时按原归属恢复旧载荷并清理已确权的暂存目录。维护诊断写入 `runtime/diagnostics`，记录阶段、拒绝码、`HRESULT` 与调用位置。详见[进程归属](../architecture/process-ownership.md)。

## 卸载与数据保留选择

Setup 会在安装根目录和开始菜单创建 `NexusPipeline.uninstall.exe` 入口。启动后先通过绑定 worker 核验实例归属，再唤起登记的 Inno 卸载器：原生引擎独占维护卸载日志，worker 负责实例租约、运行数据、安装归属，并通过持久化设置意图移除自身登记的开机自启任务。

交互式卸载提供取消、默认保留数据与显式删除数据三种选择；静默卸载默认保留数据，若此前已确认待删除意图则沿原选择续做。删除运行数据前，先通过完整只读恢复准入并冻结 `runtime` 的内容与物理身份，同卷退役后仅删除匹配对象；删除意图与 writer 交接支持中断续做，并在期间阻止 Host 重建 `runtime`。原生卸载完成后清除待删除的安装归属。处于安装门禁、保留状态或存在待恢复检查点时，正常 Host 会拒绝启动。

保留数据时移除应用载荷、`runtime/temp` 和 `runtime/desktop-profile`，保留 `instance.json`、`state`、`data`、`secrets`、安装归属和现有业务材料。显式删除数据时移除整个 `runtime`。

## 安装 worker 内部命令

Setup 与登记的卸载引擎按阶段调用以下 worker 命令，排查问题时也可调用其中的只读入口。所有写入操作均依赖当前受保护格式与真实进程归属；`--work-root` 须指向应用目录、`runtime` 与安装管理目录之外的隔离诊断目录。

```text
installer-state inspect|check-new|check-install --root <目录>
installer-state check-transition --root <目录> --work-root <诊断目录>
installer-state begin --root <目录> --transaction <GUID> --manifest <SHA256> --manifest-file <目标清单> [--work-root <诊断目录>]
installer-state register --root <目录> --transaction <GUID> [--initial-extensions <安装临时目录>]
installer-state cancel-prepared --root <目录> --transaction <GUID>
installer-state begin-transition --root <目录> --transaction <GUID> --manifest <SHA256> --manifest-file <目标清单> --work-root <诊断目录>
installer-state preserve-transition|cancel-transition --root <目录> --transaction <GUID> --work-root <诊断目录>
installer-state apply-transition --root <目录> --transaction <GUID> --payload-root <Setup 暂存树> --work-root <诊断目录>
installer-state recover-transition --root <目录> --work-root <诊断目录>
installer-state uninstall-check --root <目录>
installer-state uninstall-keep|uninstall-delete --root <目录> --transaction <GUID> --work-root <诊断目录>
installer-state uninstall-finish --root <目录> --transaction <GUID>
```

其中，`check-transition` 只读返回已核对的来源信息；`uninstall-check` 返回门禁名以及 `choose` 或 `delete` 状态。三个卸载写入入口均会核对实际父进程、冻结 worker 与原生引擎，`uninstall-finish` 还要求原生移除已完成。源码见 [InstallerEntry.cs](../../apps/installer/InstallerEntry.cs) 与 [installer-lifecycle.iss](../../tooling/installer-lifecycle.iss)。

## 插件旧工作区与历史包退役

- **已提交插件事务的工作区**：在服务就绪后由分页清理回收，当前载荷、活跃 scope、未决事务与未知对象均保留；安装与移除回执在工作区回收后仍可读取。规则见[废弃工作目录清理](../reference/extensions.md#废弃工作目录清理)。
- **历史插件 ZIP 退役**：仅从已提交来源选取候选，保留现役安装、回滚、执行与共享引用。候选判定、持有期与回执重放见[历史包与展开内容退役](../reference/extensions.md#历史包与展开内容退役)。
- **插件展开内容与包输入**：直接从持续受保护的已验证 ZIP 物化候选树，展开成员不再另写 CAS 副本；配置交换与宿主更新各自保留内容来源。完整包输入与交接见[独占下载与包验证](../reference/extensions.md#独占下载与包验证)。
