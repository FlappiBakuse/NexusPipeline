# 控制面启动与请求边界

## 监听地址、启动顺序与来源校验

Web 控制面默认监听 IPv4 回环地址；开启已保存的远端访问开关后可监听 IPv4 任意地址，但所有远端请求必须通过 Bearer 认证。端口支持显式指定或读取保存值（`0` 优先使用 `58731`，被占用时由操作系统分配临时端口，实际地址随 `host.ready` 输出）；MCP 使用独立的回环监听器。`status` 返回的 `accessAddresses` 仅投影本机已启用网卡的 IPv4 内网与公网地址及实际端口（排除 IANA 特殊用途网段，包括 `198.18.0.0/15` 基准测试网段），不做外网探测或 NAT 推测，地址展示不证明公网可达。未实现的业务资源不返回假成功，全部接口以 `apps/host/Control` 实际路由与 `contracts/schemas` 校验为准。

启动顺序固定为：实例格式与物理路径校验 → 实例独占租约 → WAL 状态库准入 → 恢复索引发布 → 启动 Kestrel。损坏的数据库及其伴随文件会改名保全，缺失的数据库从同实例用户目录重建索引，自动调度与通知等待本机确认。恢复索引中的资源隔离在 HTTP 就绪后依然生效。详见[存储](storage.md#wal-状态库)。

安全校验规则：

- **Host 与 Origin**：请求 `Host` 头必须匹配实际监听端口——本机入口仅接受该 socket 地址或 `localhost`，远程可使用同源 DNS 名或实际网卡地址；始终依据真实连接 peer 判断远程身份并核验 Bearer，`Host`、`Forwarded` 与 `X-Forwarded-*` 不受信任，也不能将连接提升为本机身份。请求携带 `Origin` 时，必须与已核实的 authority 严格同源。
- **缓存与秘密边界**：所有控制面响应附加 `no-store`。桌面原生动作另须通过[内核连接拥有权与签名](desktop-authorization.md)校验。秘密状态查询、写入与明文读取各自独立声明权限，明文读取须显式调用专用 `POST` 接口（细节见[秘密字段持久化](secrets.md)）。错误响应只返回稳定错误码与新关联 ID。
- **入口统一**：正式版 `requireAdministrator` 与 Test `asInvoker` 共用同一套业务与 HTTP 代码。组合根持有实例租约与 `WebApplication`，退出时等待服务停止并释放原生会话；桌面退出观察任务独立持有取消源、异常接收方与有界等待，不延长 Host 生命周期。CLI 固定命令直接调用同一 HTTP 接口（不接受任意 URL 或任意文件写入），`stdout` 输出单条 JSON envelope、诊断写 `stderr`、二进制输出须显式启用 `--binary-stdout true`。MCP 工具列表与调用均实时复核启用开关与写权限（两者默认关闭）；普通本机 HTTP 使用 `ControlCapabilityPolicy` 固定本机能力集合，不读取 MCP 开关。远端访问开关、远端 Bearer 与 MCP 权限在请求及长连接订阅期间持续复核。

## 已接入能力与客户端边界

下表列出当前接线范围；Web 的本机与远端权限完全由真实连接 peer 决定，不由客户端自报。

| 业务领域 | Web / CLI | MCP |
|---|---|---|
| 状态、诊断与操作查询 | `status`、`doctor`、`support`、`operation`、`capabilities`（操作查询绑定主体） | 对应只读工具（不开放 `support` 支持包） |
| 自动化定义与日程 | `automation`、`scheduling`、`resolve`、`automation-change`（删除共用定义事务） | 只读定义与日程 |
| 自动化排序 | Web 调用 `POST /control/v1/automation/reorder`（需 `automation.write`） | 不开放 |
| 脚本根目录核验 | Web 调用 `POST /control/v1/automation/scripts/root`（CLI 无单独命令） | 不开放 |
| 新格式模板与交换 | `automation-export`、`automation-attachment`、`automation-import-preview/apply/result` | 不开放 |
| 执行预演、启动与取消 | `execution-preview/start/cancel`（受理返回原 operation/run/attempt 身份） | 预演只读；启动与取消须开启写权限 |
| 通用配置值与文件 | `configuration-resources/files/original/value-preview/value-apply`、`configuration-import`（`binding resources` 汇总只读资源身份与当前修订） | 仅资源清单 |
| 原生配置编辑与专项修复 | `configuration-editor-begin/save/cancel`、`adapter-*`；账号原生编辑用 `configuration/editor/open-binding`、`save-binding`、`resume-binding` 与 `results/{operationId}` | 不开放 |
| 历史、日志与图片 | `records`、`record-summary/detail`、`record-attempts/logs/images` 及原文；内容退役仅本机 | 受限只读查询，不开放删除 |
| 通知任务 | `notifications`、`notification-save/delete/reorder/limit/test`（凭据限声明字段） | 开启写权限后开放对应通知操作，不开放通用秘密读取 |
| 宿主与服务设置 | `settings`、`service-settings`、`interface preferences`（已认证远程可读写普通项） | 不开放 |
| 专用秘密与控制令牌 | `secret-status/read/change`、`control-token-*`（仅本机；明文走专用接口） | 不开放 |
| 扩展与商店 | `extensions/details`、`extension-catalog/refresh/operation/apply/reconcile`（已认证远程可常规管理） | 不开放 |
| 本地插件投放 | `GET /control/v1/extensions/local`、`POST .../local/scan`、`POST .../local/enable`（仅本机） | 不开放 |
| 事件流与实时预览 | `events-snapshot/events`、`media-open/frame/close`（绑定运行与主体，允许已认证远程预览） | 不开放实时预览 |

`POST /control/v1/media/previews` 接收 `nexus.control.media-grant` 的 `runId` 和 `attemptId`，要求 `media.preview.grant`。返回的 `previewId` 用于抓帧和关闭，主体与步骤退场时收回会话。当前主体的步骤画面尚未注册时返回 `409 media_waiting_run`。

远程浏览器在独立认证页输入令牌，令牌保存在当前标签页的内存中。控制请求收到 `401 access_denied` 时，浏览器结束旧授权并保留目标页面，新令牌验证成功后回到该页面。
| 桌面与系统完成动作 | 固定本机授权入口；`pending`/`cancel` 提供倒计时与撤销（CLI 可撤销，不可伪造确认） | 不开放 |
| 宿主维护更新 | `maintenance-feed/refresh/prepare/operation/start/cancel`（查询绑定主体，写入仅本机） | 不开放 |

## 关键接口与协议补充

- **自动化排序与导入结果**：排序请求使用 `nexus.control.automation-reorder` v1（含 `operationId`、`expectedCatalogRevision`、`kind` 与目标顺序的完整 `ids`，`kind` 为 `script`/`user`/`queue`），提交推进目录修订及该类全部成员修订各一次，返回 `operationId`、`catalogRevision`、`isNew`（原主体重放返回 `isNew=false`，通用操作查询标识为 `automation.reorder`）。导入预览的 `requestDigest` 绑定原输入、根映射与目录修订；`GET /control/v1/automation/import/result/{operationId}?requestDigest=…`（需 `automation.exchange` 与 `operations.read`）只读返回原主体的受理、发布、取消或隔离状态。
- **原生编辑器结果与脚本根校验**：`POST /control/v1/configuration/editor/results/{operationId}`（需 `configuration.native.open` 与 `operations.read`）接收 `action`、原 `request`（保存/继续/取消另传 `sessionId`），返回会话、候选与恢复信息；未成会话的候选随本次 Host 生命周期保留。`POST /control/v1/automation/scripts/root`（需 `automation.read`，格式 `nexus.control.script-root` v1）仅只读检查 `rootPath` 是否为目录，不创建目录或读取配置。
- **执行预览**：`items` 按实际运行选取顺序返回；队列中因有效绑定停用而被排除的账号单列在 `disabledBindings`（含 `scriptId`、`userId`、`bindingId`），单脚本预览的停用说明随 `items` 返回。
- **执行启动拒绝**：当全部参与绑定均因配置权限不足而被拒绝时，启动返回 HTTP 400 和 `configuration_access_denied`，与预览的拒绝原因一致。
- **SSE 事件与保活**：数据库、恢复、执行、配置和插件状态发生变化时，Host 发布共享快照并唤醒活跃订阅。连接建立后发送确认注释，然后按序号回放最近 256 条消息。权限和 Bearer 在每次发送前复核，空闲 25 秒发送保活。序号越界或快照暂时不稳时发送 `resync` 后结束连接。写入超过 10 秒时中断连接，客户端可用最后成功收到的序号重连。
- **局域网诊断**：仅本机回环可用。打开已生效的远程访问设置或手动复查时，`GET /control/v1/local/lan-access` 以 `settings.read` 核对网卡和当前程序的 Windows 入站规则。结果可附带本机 IPv4 地址到网卡名称的映射 `adapters`（最多 32 项），供折叠列表标注来源。该映射不进入远程状态快照，不能用于指定修复目标。`POST /control/v1/local/lan-access/repair` 无请求体和查询参数，要求 `settings.write`、同源浏览器及本机原生确认。程序、IP、子网、专用网络和实际 Web 端口均由宿主确定。授权后再次核对，仅处理本程序的默认整段 TCP 阻止规则及自有放行规则。拒绝或超时后不自动重提。接口返回 `state`、`adapter`、`address`、`canRepair`，无法读取时提示手动检查，不推断其他设备可达。
- **开机注册状态**：普通 `GET /control/v1/settings` 返回已保存的设置与缓存状态。设置页打开时发送 `GET /control/v1/settings?refreshStartup=true` 核对 Windows 注册状态。
- **已保存通知测试**：`POST /control/v1/notifications/test` 返回 `202` 与 `{ operationId, taskId, isNew }`。用同一操作 ID 调用 `GET /control/v1/notifications/test/{operationId}`（需 `notifications.read`、标准小写 UUID、无 query）核对发送。结果只含 `operationId`、`taskId`、`state` 和 `protocolStatusCode`。`queued`、`sending` 为进行中，`succeeded`、`failed`、`skipped`、`unknown` 为终态。协议状态码为 `null` 或 `100..599`。操作不存在、类型不同或属于其他主体时均返回 `404`。
- **脚本每日统计**：`GET /control/v1/records/summary/scripts/days` 需 `records.read`。返回 `{ timeZone, dates, items: [{ scriptId, succeeded, failed }] }`。按最终运行结束时间分日，单脚本和队列中实际执行的同一脚本每次运行最多计一次，重试折叠到最终运行。两条序列分别统计严格的 `Succeeded` 和 `Failed`，已退役历史不计入。省略 `scriptIds` 时读取当前目录的脚本。
- **通知每日统计**：`GET /control/v1/notifications/summary/days` 需 `notifications.read`。返回 `{ timeZone, dates, items: [{ taskId, succeeded, failed }] }`。按投递终态更新时间分日，两条序列分别统计 `Sent` 和 `Failed`，通过已保存任务手动发送的测试投递不计入。省略 `taskIds` 时读取当前通知任务。
- **每日统计参数**：`scriptIds` 与 `taskIds` 通过重复查询参数传递（如 `?scriptIds=<uuid>&scriptIds=<uuid>`），每次最多 100 个标准小写 UUID。重复 ID 合并，错误参数返回 `400`。两个接口均按 Host 本地时区返回截至今天的 15 个日历日，`timeZone` 为时区 ID，`dates` 按升序使用 `YYYY-MM-DD`。每项的两个统计数组与 `dates` 同序且均为 15 项，无记录的日期补零。
- **历史查询与支持包**：历史列表按结束时间与 `runId` 升序分页，下一页须同时传入 `afterEndedAt` 与 `afterRunId`（CLI 对应 `--after-ended-at`、`--after-run-id`），严格排除末行；支持独立的 `business` 与 `lifecycle`（`completed`/`cancelled`/`interrupted`/`blocked`/`skipped`）筛选。`GET /control/v1/records/{runId}/display`（需 `records.read`）仅读取冻结定义与运行预算，缺失计时返回 `null`。历史日志接口支持 `invocationOrdinal=1..99`，`description`/`tail`/`original`/`parts` 须使用一致序号与 `snapshotSha256`。`support` 端点详见[诊断与支持材料](../operations/diagnostics.md)。
- **通用配置文档与秘密操作**：`GET /control/v1/configuration/generic/{bindingId}/{resourceId}/document`（需 `configuration.read`，查询含 `revision`、`sourceSha256`、`syntax` 及目录 `relativePath`）复用字段补丁解析器返回已校验文档供界面生成 typed selector。代理密码变更结果未知时，本机可经 `GET /control/v1/local/secrets/proxy-password/operations/{operationId}`（需 `secrets.status`）只读核查。本机设置页通过 `POST /control/v1/local/control-token/change-from-settings`（需 `secrets.write`、本机回环、同源 `Origin` 与 `Sec-Fetch-Site: same-origin`）即时更新令牌，CLI 的 `/control/v1/local/control-token/change` 保留原生确认；只有原操作完成证据与对应状态修订同时核验通过才解除未知锁定。

## 维护更新、服务重启与自动更新策略

- **服务重启**：本机与通过 Bearer 认证的远程浏览器使用 `maintenance.restart` 调用 `POST /control/v1/maintenance/restart/{operationId}`（CLI：`host-restart --id <uuid>`，无 body/query）。Host 等待当前插件清理页结束，再排空可用服务并保留进程与实例租约。`202` 返回 `restarting`、进程/实例信息与目标端口。调用方在目标端口使用同一能力轮询 `GET /control/v1/maintenance/restart/{operationId}` 至 `ready`。自动 Web 端口重启时重新尝试 `58731`。从本机扩展到远程监听时先核对活跃网卡，仅端口占用触发临时分配。固定端口绑定失败返回 `409 host_restart_port_unavailable`，操作繁忙返回 `409 host_restart_unavailable`。更新写入仍需本机 `maintenance.write`。
- **浏览器重启观察器**：`GET /control/v1/maintenance/restart-observer.js` 在通过 Web 监听、来源和远程访问设置检查后可直接加载。跨端口查询绑定原请求来源、本机或远程类别、目标地址和操作路径，且无 query。远程预检仅接受请求 `GET` 与单一 `Authorization` 请求头的 `OPTIONS`，返回 `204`。状态查询重新核对当前 Bearer 与 `maintenance.restart`，符合绑定条件的响应包含原始 `Access-Control-Allow-Origin` 及 `Vary: Origin`。关闭远程访问后应在宿主本机打开设置进行重启。
- **载荷更新与窗口意图**：`maintenance-prepare` 按精确签名源与版本准备不可变载荷并记录执行时机与窗口意图（`202` 仅表待办受理）；`start` 的 `202` 仅表交接启动。查询 `completed` 须核对 `outcome`（`updated` / `originalRestored` / `notExecuted`）。窗口模式 `headless` 保持纯后台服务（要求 `visible=false`、`route="/"`），载荷更新按 `desktop` 或 `browser` 恢复界面，后台服务自动更新采用 `headless`，普通服务重启沿用当前模式。下载沿用保存代理快照、有限响应与可信跳转并复核 `production`/`test` 身份；取消仅限持久交接之前；桌面更新交接须通过生产信任核验并证明完整 owned 进程族已停。
- **自动更新调度**：自动检查、宿主闲时应用与插件自动更新各自受独立开关控制，关闭自动应用不撤销手工待办。启动调度前先处理既有的启动待办；自动检查与自动应用均启用且具备发行信任时，启动检查最多等待 30 秒，新发现候选以 `NextStartup` 持久化并当即尝试交接（交接前失败保留供下次启动）。后台首次检查延迟 5 秒，随后每 12 小时轮询，设置修订变化时触发重评；闲时应用另要求当前工作排空且未来 5 分钟无待执行日程或排队项。`updates.sourceUrl` 为新格式 feed 的 HTTPS 根目录（以 `/` 结尾），自定义镜像仍须提供可信签名。插件自动更新跳过同摘要与降级，同版本不同字节仅在当前已核验安装来源或候选为 `Develop` 时允许（`Stable → Stable` 同版异字节拒绝，来源判定取自已核验安装事实而非调用参数）。

## 运行日志事件流

初始尾部、恢复通知和心跳立即发送。活动帧按原顺序直接编码为 UTF-8，每帧均核验日志读取权限。一次刷新只取当前已到达的帧，最多 8 帧，累计原始内容达到 64 KiB 即停止取帧。队列为空立即刷新，保留现有订阅容量、序号、缺口恢复与连接期限。
