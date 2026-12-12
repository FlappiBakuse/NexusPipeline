# 插件浏览器入口与数据端口

## 模块加载与激活代次

已安装的 managed 插件须在 manifest 中声明 `ui.contribute`、`frontend.entry`、`frontend.styles` 与前端 SDK 版本。入口 JS 必须为自包含 ESM bundle，导出 `createFrontend(transport)` 并返回符合当前 SDK 的 `FrontendExtension`。程序集、前端资源、manifest 与目录条目均独立核验原字节及兼容身份。

Host 的 `/control/v1/extensions/frontend` 返回当前已发布的激活与已校验 manifest；资源 URL 绑定 `extensionId` 与 `activationId`，只开放清单声明的 `entry` 与 `styles`，全程沿用控制面鉴权（未鉴权远程请求无法拉取模块）。浏览器通过鉴权 `fetch` 获取源码后经 Blob URL 动态导入（CSP `script-src` 为 `'self' blob:`），导入后立即释放 Blob URL，样式与路由随浏览器 scope 撤销。

加载前后均核对当前激活身份；Host 事件的 `extensionGeneration` 反映已发布激活集合，安装变更、停用与重激活会触发浏览器协调注册表，断连则取消旧连接的加载与表面。旧激活的 URL、调用、晚到结果与 SDK 端口均无法取得新激活权限。

## 业务调用与前端会话令牌

插件程序集可实现 `IExtensionFrontend`，并在激活完成时冻结最多 64 个具名 operation。`FrontendAccess` 区分读、写、秘密显示与桌面能力（后两者仅限本机授权）；写操作必须携带非空 `operationId`，读操作禁止携带写身份。Host 在同一消费作用域内复核原主体与当前权限后调用处理器，不暴露服务容器、私有 DTO 或任意文件系统。

- **客户端会话令牌**：浏览器经 `POST /control/v1/extensions/clients` 获取独立内存会话令牌并在请求头 `X-Nexus-Frontend-Client` 中携带，Host 核验后注入 `FrontendCall.ClientId`（拒绝采信请求体自报客户端 ID）。会话绑定原主体、控制面 origin 与权限，最长保留 24 小时，单 Host 上限 128 个活跃会话；远程会话另绑定创建时的 Bearer 引用与 verifier，后续复核同一引用与双方权限，凭据轮换、跨实例或缺失凭据即撤销。注销立即撤销会话并在在途回调返回前复核；`FrontendCall.ClientLifetime` 随会话退役、到期或 Host 退出取消，用于释放客户端私有秘密草稿与确认状态。无会话身份仅可使用普通公开操作，秘密确认与登录草稿必须拒绝空身份。
- **JSON 调用与媒体读取**：`FrontendTransport.invoke` 请求上限 1 MiB，返回严格解析 JSON，写响应丢失时保留原操作 ID 不自动重放；运行预览经 `preview` 与媒体 grant 使用，返回的图片租约必须显式释放，关闭 grant 不替代图片释放，也不允许旧 attempt 画面串入新任务。`FrontendTransport.image` 通过绑定的鉴权 GET 仅调用 `Read` operation，接收 `{ assetId }` 返回 PNG/JPEG/WebP；浏览器图片池核验 MIME、尺寸与预算并按租约共享 Blob（画布直接解码 Blob，`<img>` 消费者自行管理对象 URL 并在卸载时撤销）。

## 普通 JSON 文档、秘密文档与通知目标

- **普通文档（`Documents`）**：manifest 需声明 `permissions.fileAccess: ["instance-data"]`；每插件最多 64 份文档、单文档上限 1 MiB，文档名仅限小写字母、数字、连字符、点与下划线（不作任意路径解析）。保存通过同一 SQL CAS 绑定主体、扩展、文档名、原修订、内容摘要与 `operationId`：失败不消耗操作 ID，重放返回原修订/摘要而不覆盖新保存，`ReadCommitAsync` 仅允许原主体核查丢失响应；损坏或未知格式保留原字节并拒绝读写。秘密不得写入普通文档。
- **秘密文档原子提交（`SecretDocuments`）**：将 1 份普通文档与最多 32 项明确凭据变更（`keep`/`set`/`clear`）原子发布。读取仍分别走 `Documents.ReadAsync` 与 `Secrets` 端口；`WriteAsync` 校验文档与全部凭据修订，在全部候选密文核验完成前读者继续看到旧配置与旧引用，最终 SQL 事务同步切换配置、凭据并登记退役，失败即释放内存草稿。待恢复子日志同时隔离插件数据与秘密字段；未进门禁的候选可续做，部分写入无完成证据的现场保留原字节并拒绝发布。
- **通知目标只读查询（`NotificationTargets.ReadAsync`）**：需声明 `notification.submit`，在同一数据库快照核对通知目录与秘密引用，仅返回 ID、修订、名称、启用状态、配置齐备状态与渠道类型（不暴露收件人、详情或凭据，也不代表外部可达或已获投递授权）。

## 编辑草稿能力

`ExtensionSurface.drafts` 提供绑定实例、插件、编辑目标与表面的窄内存作用域，仅保留实际修改过的目标且绝不持久化：`retain` 保存普通状态，`protect` 另存秘密值并要求提供清除回调（保护对象拒绝普通 JSON 序列化）。关闭或卸载仅释放 DOM、读取、计时器与展示缓存，重开复用草稿与原修订；秘密输入重开默认遮罩，临时披露与登录授权继续独立核验。

父级取消前先递归检查整棵子树的 `guardCancel`（存在在途或未知写入时保留原操作），通过后递归调用 `settle('cancel')`；保存成功调用 `settle('saved')`；父定义保存通过 `onParentSaved` 通知并保留独立配置草稿；插件退役或界面会话结束以 `disposed` 清理全部状态。只读请求绑定视图信号，已发出写入绑定草稿信号与原 `operationId`。即时设置的活动与壁纸不注册此能力，公共交互细节见[编辑草稿](frontend-state.md#编辑草稿)。

## 激活就绪、图片存储、桌面会话与网络

- **激活就绪（`Activation.WaitReadyAsync`）**：供激活返回后的 scope 自有初始化使用，等待原安装 writer 及其所有借用释放、Host 发布恢复投影完成。每次激活共享同一就绪任务，单个等待者取消不影响其他等待者，激活停止则取消未完成初始化；`ActivateAsync` 内只登记后台任务，切勿直接等待自身安装 writer 释放。前端入口与后台读取均受此就绪边界与权限复核约束。
- **图片存储与上传**：`Images.WriteAsync` 在插件 `instance-data` 命名空间内将普通 JSON、图片引用与至多 1 张新图（按原字节 SHA-256 标识，单插件上限 32 张 / 单张 8 MiB / 总计 256 MiB）在同一 SQL 事务提交；多文档共享引用保持存活，移除最后引用时退役，损坏或孤立记录阻断清理并保全。`FrontendTransport.upload` 仅限 `Write` operation，支持 PNG/JPEG/WebP，单 Host 最多 2 路在途上传、单次上限 8 MiB，展示文件名不构成路径权限，丢失响应后不自动换 ID 重发。
- **原生桌面会话（`Desktop.ReadSessionAsync`）**：只读返回经 `NativeClientBinding` 真实 TCP 与签名握手建立的当前原生会话，会话结束即撤销；本机浏览器与远程页不能通过业务调用伪造会话，插件可据此识别真正的桌面启动轮换。
- **受限网络（`Http`）**：仅允许访问 manifest `networkOrigins` 中精确声明的 origin，复用宿主代理与受保护代理凭据（不向插件暴露密码）。每激活最多 4 路并发、单请求最长 30 秒、请求体上限 1 MiB、响应上限 8 MiB；重定向、编码与危险请求头均无法扩权。不建共享 Cookie jar，不记录请求与响应体；自定义头名接受合法 HTTP token（含下划线），禁止覆写宿主控制的传输头或注入换行。激活停止或原调用取消立即中断传输，返回前复核主体与激活状态。

## 准备钩子、贡献元数据与验证

- **首屏准备与贡献**：`activate` 可异步预读默认只读数据与本地资源，待就绪后由 `mount` 复用快照（宿主仅汇总加载状态，轮询与业务动作仍受可见性与交互控制，取消信号撤销迟到结果）。`overview.cards` 贡献通过 `dashboard` 声明唯一稳定 `key`（≤ 96 字符，小写字母/数字/点/连字符，禁占内置键）、支持语言 getter 的标题/说明、默认显隐与排序值；每插件可贡献多张卡片，插件暂不可用时宿主保留原布局键。概览卡片的尺寸、排序、显隐与记忆统一由 Host 布局编辑器管理。横幅在中档可同排，大档和超大档独占一行。插件在容器上使用继承的 `--nx-dashboard-height`、`--nx-dashboard-aspect`、`--nx-dashboard-min-height` 控制高度、宽高比和最小高度，未指定时分别取 `auto`、`2.7`、`0px`。不要另建缩放按钮或自行保存栅格跨度。manifest 的 `icon` 可指向包内 PNG/ICO（≤ 1 MiB，数据型插件亦可用），经 `extensions.read` 授权的静态图片接口核验后返回。
- **测试边界**：`storage-frontend` 覆盖真实安装资源、权限、回调排空、文档 CAS、网络边界与数据库保全；浏览器安装集成消费确定性 ZIP 并在核验安装子进程停止后启动真实 Test Host 与隔离 Edge 验证模块加载、停用与重激活。该范围不替代各插件业务、设备、正式信任或整机性能验收。
