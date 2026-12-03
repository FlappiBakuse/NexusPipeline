# 受控执行 provider

## 注册授权与消费方绑定

执行 provider 的权限唯一来源于已核验插件包与当前已发布的 `ExtensionScope`：`IExecutionRegistrationPort.RegisterAsync` 不接受调用方自报命令、角色或权限。manifest 的 `execution` 段声明入口、包内 worker、参数及可选配置资源，同时必须声明 `execution.drive` 以及 `owned-worker`、`selected-upstream` 进程权限。注册须待 `ExtensionScope` 发布后才对外可见；撤销 scope 会阻止新的获取、冻结与启动，但不会免除已启动进程族的停止与输出收集义务。

data-specialized 消费方可通过 `specialized.executionProvider(extensionId, entryId)` 引用共享执行提供者（编译器关联仅用于编译，不授予执行权）：冻结步骤的 `extensionId` 保留消费方身份，`provider.extensionId` 及安装锁、包归档与激活绑定实际执行提供者，双方及独立编译器的引用一并纳入受理资源集，控制通道与 launcher 绑定实际提供者。共享 worker 搭配专项 adapter 时，账号配置仍由专项资源契约校验，提供者不得再声明配置资源覆盖同一目标。

受控包入口核验 ZIP 与部署目录的完整文件集、内容摘要与物理身份，拒绝链接、多余/缺失文件及包外 runtime 文件（生产签名信任由扩展安装 owner 提供）。总计划冻结原 manifest、包归档、激活、worker、上游映像、参数与 runtime 文件身份；输入准备持有只读租约，历史读取沿用不可变引用而不依赖当前部署目录存活。

worker 复用主步骤的原生 Job 与配置 controller：挂起创建根进程 → 持久登记完整身份 → 恢复主线程；配置父子作用域共享同一真实进程族并分别保存停止闭包。退出码、worker terminal、业务判定、生命周期与配置恢复各自独立保存，退出码为 0 不能补出缺失 terminal，terminal 成功也不能代替业务成功或完整停止证明。

## 控制通道与优雅停止

Host 通过 `stdin` 向 worker 传入单次 `nexus.execution.provider-bootstrap`/1，`stdout`/`stderr` 保留为原始输出。worker 使用 SDK 的 `ExecutionProviderChannel` 连接 bootstrap 指定的本机命名管道；Host 核验管道客户端 PID 与根进程身份后发送 ACK，SDK 自动发出首条 `started`，随后以连续序号发送 `progress` 与首个 `terminal`。每条消息绑定实例、操作、父 journal、run、attempt、步骤、入口、激活、计划摘要与随机 nonce，跨 attempt、nonce 或乱序/超长消息无法发布 terminal。

```csharp
await using var channel = await ExecutionProviderChannel.ConnectAsync(
    Console.OpenStandardInput(), cancellationToken);
await channel.PublishProgressAsync("running", cancellationToken);
await channel.PublishTerminalAsync("succeeded", "provider_completed", cancellationToken);
```

- **帧配额与发布顺序**：bootstrap 与控制帧记录各限 2 MiB，单条事件 ≤ 16 KiB，最多 10,002 条事件（进度记录为最终 terminal 预留字节与序号；计划冻结前按同等编码校验 bootstrap 体积）。原始输出继续使用绑定级共享额度，控制帧不替代 stdout 读取或业务判定。terminal 经原原生 owner 的不透明证明、实例发布队列与最新 SQL 门禁发布：取消先受理时后续 terminal 仅记诊断，已发布 terminal 不被后续取消改写；物理 journal 领先 SQL 时仅对账原不可变前缀，SQL 失败不改通道身份且不生成成功收据。
- **协作式优雅停止**：manifest 声明 `execution.gracefulStop=true` 时，worker 通过同一认证通道接收停止帧，SDK 的 `Stopping` 在 Host 请求停止或通道失联时触发，worker 应停止接新输入、结束原生任务并排空回调与 Agent 后退出。Host 仅对冻结且与 manifest 相符的声明给予协作窗口（最长为停止预算的一半且不超过 10 秒，消耗原停止预算），窗口结束后仍由原生 owner 强制停止并核验完整进程族退出，worker 自报清理不能替代该证明。

## 冻结项目读取与 Worker 工作目录

- **冻结项目通道**：含编译快照的步骤会在 bootstrap 中提供绑定快照 SHA 的独立本机管道 `project`。`ExecutionProjectReader` 仅读取原计划内的完整资产与资源树，不重编译，也不接受任意磁盘路径或 blob 地址。Host 在 ACK 与每次请求前后复核管道客户端仍为存活的根 worker（同进程族其他子进程亦不可借用）、原生 owner、提供者激活与实例租约；terminal 后关闭读取。manifest 返回执行 view、根资产名与资源树元数据（资产与树项每页 ≤ 16 项），内容按精确资产名或树名加相对路径以 ≤ 128 KiB 分块返回 Base64、完整大小与 SHA，单次运行上限 100,000 次请求 / 累计 4 GiB，Host 首次打开即核验摘要并保持最多 32 个只读句柄。适配器可通过 `executionTaskId` 将业务 ID 映射到编译器独立 occurrence，Host 校验唯一性并冻结同序 `selection.executionTaskIds`（未声明则沿用原任务 ID）。
- **私有工作目录**：Host 在当前 runtime 的 `work/<nonce 128 位前缀>` 下独占创建根目录、`inputs` 与 `outputs`，bootstrap 绑定三者路径、卷号与物理文件身份。worker 仅经已认证的 `ExecutionProviderChannel.OpenWorkspace()` 借用并核验物理身份（拒绝链接、替换目录或重复借用），分配前校验输出 CWD 的 Windows 路径长度预算。每次文件操作前核验借用与停止信号，输入物化与原生输出严格分离，不污染原脚本目录。全部 writer 进程族确认停止后，Host 才将原 `outputs` 归档（上限 256 项 / 64 MiB，拒绝链接与多硬链接）为不可变输出 artifact 纳入 collected 证据与 GC 引用链，后续重读均读取归档而不重开可变工作目录。

## 配置绑定与恢复

`execution.configurationResources` 声明稳定的 `resourceId`、声明序号与定义修订；专项配置契约绑定扩展、入口与资源声明，通用快照不可混用。配置概览、本地导入、预览、冻结与运行准备共用同一声明 owner，要求声明完整覆盖绑定脚本的配置路径。导入复用配置批次与 CAS，发布前复核激活权限；输出快照、差异同步与原现场还原复用配置交换 owner，全部 writer 确认停止前不得还原。

冷重启绝不重放未知 worker 副作用：原 Job 完整停止证明缺失时，即使根进程已死仍拒绝可写启动并保留现场；已有完整持久收集证明时，恢复沿用原事实与输出，保留 `Interrupted` 并完成配置还原。控制帧、bootstrap、原始输出与配置输出均受 GC 引用链保护，引用扫描不重开当前部署目录或待删内容。

## 目标控制通道

启用 `execution.targetControl=true` 须同时声明 `gracefulStop=true` 并具备冻结运行目标。bootstrap 中的 `device` 授权绑定本次 nonce 专属本机管道，仅校验根 worker 进程（子进程不可借用），请求严格校验字段与连续序号。`ExecutionDeviceClient` 拉取原始尺寸 PNG（每帧分配新 `frameId`、长度与 SHA，每连接仅留一帧，上限 100,000 请求 / 4 GiB，不经 UI 360px 缩放），复用现有目标 owner、只读预览域与受管 helper，每次动作重验进程、窗口、尺寸与预算。

- **PC 后端**：支持点击、拖动、单触点、键盘、文本与滚轮，按下状态归当前借用持有，完成或取消时自动释放所持按键与触点。截图支持 `PrintWindow`、`GDI`、`ScreenDC`、`FramePool`；鼠标与键盘分别支持 `SendMessage`、`PostMessage`、`SendMessageWithCursorPos` 或 `Seize`。`configure` 须在首个设备操作前完成且随后锁定不可变。`ScreenDC` 先由输入 owner 提升目标窗口并在捕获前后校验客户区位置、可见性与遮挡；`FramePool` 从窗口合成帧裁出客户区并复核尺寸位置（保留桌面合成圆角）；`Seize` 核验目标已获前台焦点后发送原生输入（绝对坐标映射虚拟桌面，释放按键不依赖前台）；带光标定位的手势结束时还原光标位置（若用户中途手动移动则保留用户位置）。提供 PC 设备通道的执行会占用桌面互斥资源，防止多任务争抢焦点，且不向浏览器暴露远程控制入口。
- **Android 后端**：截图与鼠键均选 `adb`，使用冻结的通用 ADB endpoint 或 MuMu index，支持连接、状态、点击、滑动、完整按键、ASCII 文本（拒绝 `%`）、有限时 shell 及仅限冻结 package 的启停（持续按键、触点、滚轮与其他后端返回不支持）。命令在原 worker Native Job 内作为受管子进程执行，启动核验工具身份，完成/超时/取消须证明整个命令进程族退出；单流上限 64 KiB、会话累计 64 MiB，超限或设备映射变化即关闭通道且不重放；MuMu 每条命令前后复核 index、endpoint 与在线状态。

## 独立 launcher 与验证边界

可选的 `execution.launcher` 必须来自同一已核验插件包，且声明不写受管配置并遵循 worker terminal 协议。Host 在配置安装后、主 worker 启动前为其建立独立 Native Job（launcher 启动不替代主 worker 业务判定）；仅当主 worker 的持久 terminal、全部必要 writer 停止与输出收集全部确认后，才允许转交该 Job 的保留生命周期（后置钩子仍须停止收集后再还原配置）。保留期只延续精确的包与扩展 Reference 子集，不延续 Mutation 权限；待原 Job 证明完整进程族退出后，发布独立不可变结束记录与 SQL 索引并释放引用，不修改已提交父 journal。重启仅从已核验保留意图恢复精确引用；缺少完整停止证明则持续保留引用或维持隔离，不重放外部副作用。

专项分组 `storage-provider` 覆盖受控包、冻结输入、真实 worker、取消、SQL 故障、配置还原、强杀恢复与 GC；原生报告与完整后端收尾分别登记，独立 SDK 消费者及局部插件纵切不代表全部官方插件完成。
