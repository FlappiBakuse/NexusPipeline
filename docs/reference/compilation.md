# 选定项目编译

## 编译器注册与调用权限

managed 插件通过 `ExtensionActivationContext.Compilers` 注册只读项目编译器，manifest 须同时声明 `source.compile`、`managed.compilers` 与 `selected-script-root` 文件权限。data-specialized 插件则通过 `specialized.compiler` 引用其他插件的 `extensionId`/`compilerId`，并声明相同的选定根读取权限（清单不提供任意根路径，且禁止插件自引用为外部 compiler 依赖）。

`ProjectCompilerRegistry` 仅解析已发布的激活，注册随 scope 清理；回调执行期间保持使用引用，撤销时先取消并排空回调再释放注册。`InstalledCompilerPort` 复用安装消费作用域，在回调前后复核安装状态与权限，并将原调用与激活取消信号透传给提供者。`IProjectCompiler.DiscoverAsync` 返回提供者自定义的选择 JSON，`CompileAsync` 返回完整内容图与有界执行 JSON，普通 JSON 本身不授予任何源码访问权。

## 只读来源、资源树与配置挂载

- **受控源码读取（`SelectedProjectSource`）**：从绑定、脚本与脚本根目录获取真实路径并冻结定义与物理身份。每个只读文件独立持有物理 Reference 声明及文件/父目录句柄，返回给编译器的缓冲区与 Host 原始字节隔离；目录读取记录完整成员与物理身份，缺失文件与缺失父目录保留负读观察以防新增文件改变回退结果。单次编译源码上限为 128 文件、单文件 8 MiB、总计 32 MiB，以及 128 个目录观察和合计 4,096 个目录成员；拒绝符号链接、路径越界、大小写别名与越权调用。`SelectedSourcePort` 在回调结束时关闭，不可滞留读取；封存大内容走 `ImmutableBlobStore` 流式接口，不受普通 2 MiB JSON 配置上限限制。冻结与发布前的 `RequireCurrent` 复核定义、目录、存在性、物理身份与已持文件；同一捕获期复用目录观察，完整重扫留在封存与使用边界。
- **原生资源树捕获（`CaptureResource`）**：从同一选定根捕获原生资源子树为 `FileTreeArchive` 与 `TreeReadLease`。单次上限 4,096 项，最多 8 棵树、累计 1 GiB，不占用源码的 128 文件配额。`CompilationResult.ResourceTrees` 给出相对路径，由 Host 独立捕获（目录观察不授予原生运行权）；可通过 `IncludedPaths` 声明 1–128 个互不重叠、无嵌套、无越界与大小写别名的精确相对路径，`null` 表示非空整树。归档期间持续持有源文件和归档 blob 的只读句柄，后续整树归档重扫整棵树、子集归档重扫声明成员及祖先目录，出现声明外项或声明项缺失即整份拒绝。
- **已保存配置挂载（`ProjectConfigMounts`）**：将同一绑定已声明且保存的账号配置映射到选定项目内的原相对位置（仅限同一脚本根内的配置路径，无外部隐含别名）。文件与目录均从不可变修订和 blob 读取，不回退当前磁盘，即使当前脚本目录存在其他账号的文件也不会替代保存内容；保存目录中缺失的成员继续返回缺失。配置读取与普通项目文件共用 128 文件 / 32 MiB 预算，整份保存修订保持 Reference 预留，文件标记与读集绑定原绑定/配置修订、契约与 SHA；源码端口提供虚拟目录与 `Configurations` 身份，选择 JSON 不能自报配置已挂载。

## 编译资产图与公开预览

`CompilationResult` 通过 `RootIndex`、`Assets`、`ExecutionView` 交付编译产物，每项 `CompiledAsset` 包含名称、类型（`Artifact` / `Index` / `Page`）、完整字节与图内引用。Host 独立复制字节、计算 SHA 并校验名称唯一、闭合无环与无孤儿资产（编译器自报内容不构成路径或权限）。整图预算：总计 ≤ 32 MiB，最多 8 个 `Artifact`、8 个 `Index`、4,096 个 `Page`；单个 `Index` ≤ 512 KiB、单个 `Page` ≤ 64 KiB、执行 JSON ≤ 256 KiB。完整 `Artifact` 独立存储，执行期无需一次展开全部 schema 页。

`CompilationResult.PreviewIndex` 单独声明供浏览器读取的公开子图（`null` 表示不公开预览）：公开根必须为 `Index`，其可达节点只允许 `Index` 与 `Page`，若引用任何 `Artifact` 则整份拒绝。完整 `RootIndex` 与私有节点不因此公开；插件须保证公开子图不含秘密、原始配置快照或私有执行内容。

`ProjectPreviewService` 将已保存选择重新编译为不可变预览（最多同时缓存 8 份，每份存活 2 分钟）：每次分页复核调用者、绑定、脚本/根修订、物理根身份、双方安装与保存配置读集，返回精确原字节的 Base64 与原 SHA 以防 JSON 重编码改变内容身份。预览持有 blob Reference，在释放、过期或客户端结束时清理；客户端撤销后立即拒绝读取，后台最多 5 秒内清扫残留缓存引用。

## 控制面入口、冻结计划与 Jint 读取

- **统一入口**：Web、CLI、MCP 通过 `ProjectUseCases` 共用 `context`、`discover`、`select`、`preview`、`page`、`release`（HTTP 为 `POST /control/v1/projects/{action}`，CLI 用 `project-` 前缀，MCP 用 `project_` 前缀且不额外开放配置写权限；`select` 要求 `configuration.edit`，其余要求 `configuration.read`）。前端通过 `FrontendTransport.project` 在绑定编辑表面调用，Host 按实际绑定与已安装 consumer manifest 解析 compiler，不采信浏览器自报权限；预览绑定主体、客户端与绑定，不能经普通项目端口跨读。
- **冻结编译与执行绑定**：`ProjectCompilationService` 复核 consumer 与 provider 双方安装证据、已发布 runtime、权限与调用，在同一作用域冻结完整内容图、源码、配置读集与原生资源归档（保存配置与原生资源树重叠时拒绝读取当前磁盘替代账号内容）。任务消息以 `compiled.fingerprint` / `canExecute` / `view` 绑定快照而不改动原配置资源；资源 `relativePath` 来自实际声明与冻结历史。当 `CompilationResult.CanExecute=false` 时保留完整只读产物供发现与修复，但计划捕获与历史计划绑定均拒绝其执行。
- **Jint 读取与历史回放**：Jint 的 `nexusReadCompiled(assetName, jsonPointer)` 仅读取该快照声明的资产（单次 ≤ 256 KiB，累计 ≤ 2 MiB、≤ 128 次，用毕关闭），JSON pointer 严格校验精确对象键与规范数组下标，响应禁止回传 `compiled`。`ProjectChoiceStore` 以独立配置修订 CAS 保存绑定选择并计入编译指纹；`UseSavedAsync` 持有快照与引用预留；`AdapterPlanCapture` 固定双方安装锁与配置读资源，通过 `ProjectReadLease` 借用父预留（父预留结束即失效）。GC 引用发现覆盖编译图、保存配置与原生归档的全部 blob；历史 `observe` 与 `retry` 直接重开原接受计划的冻结内容，不以当前编译器重编译替代历史证据。

## 脚本项目编辑与纯数据只读资料

项目命令通过互斥的 `scriptId + expectedScriptRevision`（脚本级）或 `bindingId + expectedBindingRevision`（绑定级）选择归属。脚本编译直接读取已声明的脚本根与配置资源，不虚构虚拟账号或借用绑定快照；脚本选择以独立文档修订 CAS 保存，操作 ID 绑定调用者、脚本修订、编译器提供者与完整选择，支持幂等重放。脚本与绑定编辑区共用项目端口、编译器与预览，但会话身份相互隔离：脚本预览不授予执行权，脚本选择保存不影响绑定配置或上游原文件，且脚本命令拒绝一切秘密写入与关闭秘密操作请求。

纯数据专项可声明 `readOnlySources`（有限的 JSON/JSONC 文件闭包），同样受 `SelectedProjectSource` 128 文件 / 单文件 8 MiB / 总计 32 MiB 限制，冻结在现有 blob owner 中并在计划受理后供观察与重试读取。声明了只读资料的执行享有 128 MiB 累计分配额度（含宿主读取与解释器解析），其余调用维持 32 MiB；语句数、递归深度、2 秒超时与输入输出预算保持不变。
