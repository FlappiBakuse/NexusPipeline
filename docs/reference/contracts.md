# 契约、Schema 与 SDK 边界

所有自有 JSON 协议以 [contracts/schemas](../../contracts/schemas) 为唯一 schema 权威，控制面路由与权限边界以 `apps/host/Control` 与[控制面启动与请求边界](control-http.md)为准，持久化格式的读写规则与错误处理由各自运行 owner 维护。自有格式统一从整数版本 `1` 起步；Host 应用、官方插件包与 SDK 各自独立管理版本号。

代码生成与检查命令：

```text
python tooling/contract_codegen.py
python tooling/contract_codegen.py --check
python tooling/nexus.py check --scope contracts
```

生成器输出 C# 与 TypeScript 消息类型；公共语义兼容指纹由 `contracts/fingerprint.json` 维护，完整源码来源由每次构建的 `sourceManifest` 实时记录，计算与刷新流程见[SDK 导出与身份](sdk.md)。

生成的静态类型不能替代运行时校验。接收外部输入时，先复制为独立的有界字节缓冲并严格解析（拒绝重复键与超深嵌套），再对照内嵌 schema 执行离线引用验证，并对 UUID、日期与绝对 URI 做显式格式检查。固定 schema 的校验缓存最多保留 8,192 条「schema 名 + 长度 + SHA-256」键，不保存原始 JSON、DTO 或明文；每次读取仍执行独立严格解析，缓存本身不授予领域关系、SQL、物理文件、恢复或副作用权限。

## 扩展生命周期与权限

SDK 只向插件传递显式资源所有权，不暴露 DI 容器、Core 内部类型、数据库或任意 Host 服务。扩展注册须待激活完成后才对外可见；停止时先撤销贡献，再触发取消并按注册逆序清理资源。迟到注册的资源会在返回前即刻释放；单个清理失败不会跳过其余资源，但会使整个停止操作标记为失败。

插件 manifest 的 `contractFingerprint` 绑定实际 SDK 契约字节，同时适用于 managed 与 specialized 插件包。managed 激活在构造扩展实例前先校验 manifest、扩展身份、SDK 版本/指纹与最低 Host 版本，失败则回滚该 scope 的全部部分注册；浏览器前端握手同样绑定当前指纹。包签名、安装事务、回滚保护与生产激活由 Extensions owner 统一编排。测试用的受控 DLL 或脚本夹具不能替代正式包签名信任，也不代表 managed 代码运行在安全沙箱中。

## 自动化定义与受控执行

- **定义交换**：`nexus.automation.bundle`/1 描述定义关系与相对根路径，由 Automation 用例执行预览、完整引用校验与事务导入/导出，拒绝重复 ID、悬空引用、越界路径与旧格式。附件准备与定义公开共用持久化操作事实，秘密字段不随普通 bundle 导出。
- **执行计划与尝试**：`nexus.execution.plan`/1 冻结总计划（绑定定义、修订、映像/runtime 与物理根），`nexus.execution.run-attempt-plan`/1 描述单次尝试（绑定独立配置计划、日志前态与输出目录）。worker 响应必须匹配 phase、operation、run、attempt 与冻结计划，单靠 schema 合法不授予调用身份。物理输入租约、持久重试与恢复边界见[状态存储](storage.md)和[执行计划与准入](execution.md)。
- **执行 provider 与专项适配器**：`IExecutionRegistrationPort` 用于注册经核验的执行包入口，控制通道帧与 `stdout` 分离，详细规则见[受控执行 provider](execution-providers.md)。数据专项通过 `nexus.task.adapter`/1 交换任务与资源（配置资源携带 Host 提供的正整数 revision）：`discover` 与 `configuration` 阶段只接收实际选择，不携带 run、attempt 或计划摘要；`observe` 与 `retry` 阶段仅由真实运行步骤调用，绑定原总计划摘要与独立尝试，不能凭任意运行 UUID 取得调用权。
- **配置补丁与 Jint 沙盒**：`nexus.config.patch`/1 提案绑定原 `operationId`、资源 SHA 与 revision，实际授权、CAS、journal 与提交归 Configuration owner，`observe` / `retry` 不具备补丁提交权。专项入口核验 scope、能力、脚本摘要、schema 与当前调用身份，禁止自行抬高重试安全级别。Jint 引擎仅接收纯 JSON，不暴露 CLR、文件、网络或 Node 对象，并受语句数、内存、递归深度、执行时长与取消预算约束。各专项的业务适配与上游实测范围独立维护，不从通用夹具推论全部插件完备。

## 秘密、调度与通知

- **秘密端口**：`SecretDraft` 与 `SecretChange` 托管短期明文内存，释放后禁止读取，且禁止普通 JSON 序列化/反序列化。`IExtensionSecretPort` 向 Secrets owner 明确传递 `keep`/`set`/`clear`、`operationId` 与 `expectedRevision`；每次调用复核激活、声明权限、主体、字段与读写权，失败与迟到结果均立即清零临时明文。DPAPI、密文文件与恢复细节见[秘密字段持久化](secrets.md)。
- **调度端口**：`IScheduleRegistrationPort` 注册宿主回调的 work provider，scope 停止后自动取消并拒绝迟到结果。回调绑定 occurrence、run、attempt、秘密主体、deadline 与选定通知任务；宿主提供只读冻结计划入口并按已发布计划修订执行，扩展不得自建第二套 occurrence、重试或幂等权威。详见[持久调度、重试与完成动作](scheduling.md)。
- **通知端口**：`INotificationSubmissionPort` 只接受冻结调用中已选定的任务 ID 并沿用宿主分配的通知 `operationId`，不接受任意收件地址。队列回执仅代表受理，不等同外部送达；已提交后收到取消仍返回原受理回执，未提交失败保留真实错误。宿主持久化来源快照、任务顺序与投递身份，明确区分 `Queued`、`Sending`、`Sent`、`Failed`、`Unknown`：未知送达不自动重发，通知失败不回滚原执行结果。测试发送复用相同配置与秘密读取规则，普通响应不回显凭据。

## 媒体预览与控制面

`IMediaPreviewRegistrationPort` 注册媒体预览提供者，激活成功前不可见；`IRunScreenshotPort` 每次调用实时复核运行授权，`nexus.media.capture` 与 `nexus.media.frame` 绑定 instance、run、attempt、预览与单次请求。单帧 PNG 上限 8 MiB，完整核验摘要、尺寸、像素预算、数据流与格式，关闭预览或撤销权限后立即拒绝迟到帧。执行归档截图（`source` / `root` / `collected`）与实时媒体预览授权彼此独立，互不授予设备控制权。

`/control/v1/capabilities` 公开当前客户端可用能力；桌面会话与原生动作授权见[桌面原生授权](desktop-authorization.md)。Web、CLI、MCP 与媒体入口统一遵循[控制面启动与请求边界](control-http.md)。产品不保留旧格式读取器、旧 `/api` 路由或旧 SDK 别名。
