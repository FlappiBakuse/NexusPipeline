# 桌面原生授权

## 进程注册与内核 TCP 身份校验

Host 的 `desktop` 入口负责拉起固定载荷中的唯一 Electron 壳，并在启动前挂接完整进程族观察；也支持由受信任的本机启动器显式传入 `--native-client-pid`（此类外部注册仅授予原生动作身份，不授予维护更新所需的进程族拥有权）。

注册发生在打开 `runtime` 之前，绑定目标进程的 PID、内核创建时间、映像路径与 SHA-256、用户 SID 及提权状态，拒绝跨用户注册。注册时校验完整映像 SHA-256，并在 Host 整个生命周期内保持进程与映像的只读句柄打开；进程句柄必须处于未退出状态，已退出进程不具备原生拥有权。该参数属于启动期权限边界，不接受 HTTP 请求体或请求头自报的 PID。

`GET /control/v1/desktop/session` 与 `POST /control/v1/desktop/authorize` 仅接受已登记主进程真实持有的 IPv4 回环 TCP 连接：

- Platform 通过 Windows TCP 进程归属表核对完整连接四元组，再凭保留句柄核对创建时间、映像路径、用户 SID 与提权状态，并确认当前映像路径仍指向注册时固定且禁止写入的同一卷与文件 ID。
- 查询失败、身份变更、进程退出或归属不唯一时一律拒绝；请求头、自报 PID、同源网页或同用户的其他进程均不能替代内核连接证据。未登记原生进程时，Host 不映射这两个端点。

## 签名会话与动作边界

每次 Host 启动生成全新的 `clientId`、`sessionId`（绑定持久 `instanceId`）以及仅驻留内存的 P-256 私钥。会话与动作授权响应采用 `nexus.desktop.proof` v1 封装，对原始 payload 字节使用 SHA-256 与 IEEE-P1363 格式的 ES256 签名。启动器须先核验真实 Host 进程拥有权，再向桌面壳提供 SPKI 公钥（桌面壳绝不从未经核验的 HTTP 服务自取信任锚）。

- **防重放与上限**：连接请求携带新 `correlationId` 挑战，会话响应须精确回显；桌面壳校验固定公钥、当前 schema、实例、代际与关联 ID。单个会话内每个 `correlationId` 至多批准一次，单会话请求上限 4,096 次（超限拒绝新动作并保留旧标识防重放），未确认结果禁止自动重发。动作请求体上限 8,192 字节，响应禁止缓存。
- **受限动作集**：Core 仅授权枚举的文件选择、目录选择、无凭据 HTTPS 外部链接打开与关闭请求。批准响应只表明 Host 同意该动作，不代表窗口已完成操作；桌面壳执行前还须核对 frame/source、文档代际、会话与关联 ID。不提供任意路径读取、命令执行或通用 invoke；文件内容不经该授权入口，取消选择不返回路径。

## 插件桌面绑定与网页登录捕获

插件使用桌面能力须将已鉴权的 frontend client grant 与当前原生桌面会话绑定，仅登记主进程的真实 TCP 连接可建立绑定，且客户端 ID 须与 grant 完全一致。Electron 主 frame 先验签再发布绑定；文档换代、退出或 grant 退役即撤销资格。

- **只读与交互分离**：`Desktop.ReadClientAsync` 仅查询 `IsBound` 与 `CanCapture`，不授予交互权限；`RequireClientAsync` 则要求当前注册的 Desktop 操作、原 client 与两端生命周期全部有效（普通调用、自报 `IsLocal` 或全局桌面在线状态均不能替代）。`Desktop.CaptureAsync` 另需声明 `desktopAccess: ["interactive-login"]` 与明确的 `loginOrigins`（不借用后台网络源权限），且 `CanCapture` 依赖原生主进程近期的采集协议确认。
- **受控登录壳与数据边界**：Host 冻结允许来源、Cookie/Storage/被动 JSON 选择器、完成谓词与可选登录点击规则（点击规则仅在已登记 HTTPS 起始页主文档运行，最多等 30 秒，由桌面执行固定 DOM 匹配点击）。登录壳主 frame 提供前进、后退、刷新、取消与完成，与官方页面分离装载；用户点击完成后才采样并验证候选，秘密结果仅以可销毁内存草稿返回，禁止普通 JSON 序列化。预检与 Core 共用上限：单值 32,768 UTF-16 代码单元、合计 65,536、最多 28 项、JSON 深度 16、拒绝重复键（桌面限额由 `tooling/browser_login_contract.py` 从 Core 生成）。
- **隔离清理与超时**：每次采集使用独立内存分区，须待主窗口与受控弹窗关闭、网络结束且存储缓存清理完毕后才确认结果。原请求、client 或激活退役后拒绝迟到候选，并保持 SDK 借用直至原生清理确认或进程确切退出；清理超时报告 `browser_login_cleanup_unconfirmed`，保留未释放声明并拒绝迟到秘密。Desktop 插件 HTTP 上限 6 分钟、采集等待上限 5 分钟（普通业务调用维持 30 秒），取消信号同步传播至采集 owner。

## 退出与维护许可

生产桌面基于[Electron 选型](../decisions/desktop-shell.md)，装配入口见[桌面模块](../../apps/desktop/README.md)。Host 向自己拉起的桌面壳传入本次启动公钥，原生动作仍逐次核验真实 TCP 连接。

- **普通退出流程**：Core 生命周期 owner 先冻结新写入并等待已准入工作结束；恢复索引须就绪（已持久化且身份与停止证据完整的配置恢复项可留在原地供下次启动处理，其余未决事项会拒绝退出并恢复接纳）。桌面壳先等待 renderer 给出写入准备答复（10 秒时限，仅返回 `ready` 或 `pending-writes`，普通草稿不触发确认且随会话释放），再向 Host 发起单个关联退出请求（Host 最多等 25 秒返回 30 秒有效期的签名许可或签名拒绝；等待期断开会撤销排空，超期未退出则撤销许可并恢复接纳）。重复退出合并至同一上下文；页面换代、销毁或准备超时撤销旧 token，preload 结清失败 IPC；准备与许可期间以非模态提示冻结新写入，失败后恢复写入并保留草稿。原生进程族退出后 Host 再次核对许可条件才结束进程。
- **托盘与并发锁**：托盘显示与双击独立于变更锁，右键菜单选定动作后立即释放菜单请求锁；退出等待期间仍可唤回窗口或打开菜单，失败与超时会释放动作锁并恢复显示窗口。
- **维护交接与服务重启**：`GET /control/v1/desktop/maintenance` 专用于向当前原生会话签发维护退出许可（空轮询不消耗动作关联 ID 额度，也不占用原生动作锁）。收到维护许可后，桌面壳等待进行中的原生动作结束、复核文档代际与期限并取得 renderer 准备答复后自然退出（缺答复不强杀）。维护流程等待根及全部 owned 子进程句柄结束、清单与 Job 计数吻合，再释放旧映像句柄并拉起维护程序：启动交接等待 60 秒、本地载荷校验与替换 5 分钟、新候选握手 60 秒；候选须在确认维护程序退出后提交更新，再按冻结的窗口模式、可见性与路由意图启动普通 Host（维护程序退出不代表 HTTP 已就绪）。普通服务重启则保留 Host、桌面进程与实例租约，经本地管道发布新回环地址，由原窗口刷新并建立新代次签名会话。

原生与协议参考：[GetExtendedTcpTable](https://learn.microsoft.com/en-us/windows/win32/api/iphlpapi/nf-iphlpapi-getextendedtcptable)、[Electron 安全指导](https://www.electronjs.org/docs/latest/tutorial/security)、[WebView2 WebMessageReceived](https://learn.microsoft.com/en-us/dotnet/api/microsoft.web.webview2.core.corewebview2.webmessagereceived)、[.NET DSASignatureFormat](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.dsasignatureformat?view=net-10.0)、[Node crypto.verify](https://nodejs.org/docs/latest-v24.x/api/crypto.html#cryptoverifyalgorithm-data-key-signature-callback)。
