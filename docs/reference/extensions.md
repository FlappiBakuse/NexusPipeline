# 扩展包、安装与实际运行时

`Core.Extensions` 维护插件安装与适用性策略，Platform 负责目录信任、物理载荷、运行时激活与持久安装记录，Host 负责组合服务。当前版本基线为 SDK `0.1.0`、Host `0.18.0`、官方插件 `0.5.0`。仅接受当前 `managed-code` 与 `data-specialized` 两类 manifest；需明确的是，managed 插件运行于宿主进程内，不提供代码沙箱隔离。

## 目录信任、签名缓存与安装工作流

- **目录签名与防降级**：官方商店目录来自固定 HTTPS 根与内嵌 P-256 SPKI/keyId，对 catalog 原始字节做 SHA-256/P1363 验签；指针、目录与签名均做有界读取、严格 schema 与重复成员检查，并核对条目身份、manifest、包大小/摘要与 Host/SDK 兼容性。`stable` 与 `develop` 分别持久化最高序号、同序号摘要与已接受代际，新目录与新安装不得低于通道下限或以同序号替换旧内容。缓存读取每次重新核验原字节与当前信任根。商店 HTTP 客户端禁用自动重定向（元数据禁跳；包下载每跳须满足固定来源策略，最多 3 跳）、Cookie 与解压转换，artifact 流式校验长度与摘要并拒绝范围或编码响应。完整本机 bundle 内容与已验信缓存完全一致时，重复装配不新增目录受理操作。本地验收 Test Host 可通过 `install-bundle --runtime-root <runtime> --bundle <目录> --channel develop` 离线升级同版本异内容测试包（保留启用偏好与业务数据）。
- **生产信任配置**：生产商店与 Host 更新共用随源码冻结的内嵌 `src/platform/Security/release-trust.json`（`nexus.release.trust` v1，运行目录、HTTP 响应或设置均无法覆盖）：`state="unconfigured"` 明确表示未配置正式信任；配置正式公钥后须重建软件，包含 `keys`（keyId → Base64 SPKI，仅 P-256）、`storeRoot`、`feedRoot`、`artifactRoots` 与四个通道下限（`storeStableFloor`、`storeDevelopFloor`、`updateStableFloor`、`updatePrereleaseFloor`），拒绝重复/未知字段、测试 keyId、夹具公钥或保留测试域名，绝不含私钥。重新激活已安装插件仍校验原目录签名、当前信任根与原包；新目录撤下旧条目或提高新准入下限不撤销已有安装，但撤销对应密钥会阻止重新激活。
- **安装任务去重**：可信安装工作流先查持久受理再下载冻结选择的条目（目录变化不替换用户已选请求）；同主体、同请求共享同一宿主持有任务（内存上限 32 个未完成请求），客户端取消仅分离等待，宿主退出才取消原任务。移除插件基于原安装证据与资源租约完成，不依赖网络或新包发行信任。

## 独占下载与包验证

插件包与 Host 更新共用 Platform 的 `OwnedDownloadStaging`（独占目录、文件与资源租约、落盘摘要、重开身份核验与逐对象清理），两域各自负责大小上限、命名、错误码与签名核验；插件将已验证的包副本转入 `runtime/extensions/.receipts`，安装清单在同目录保留签名来源材料。

下载独占创建 `runtime/temp/downloads/extension-<operationId>/payload.zip`（绝不接管同名旧目录），成功后持续持有只读句柄交 `VerifiedExtensionPackage` 复核；失败清理逐对象核对真实身份、大小、摘要与父目录，发现未知子项则保留并报错，绝不递归强删。ZIP 读取器拒绝路径逃逸、大小写别名、重复节点、符号链接、异常元数据及 CRC/内容不符。候选树直接从持续受保护的已验证 ZIP 物化，成员不再另写 CAS 副本；计划与 footprint 完整记录成员大小与摘要。`prepared authority` 绑定实例、资源根、目录、原 archive 与 manifest，消费前实时复核。

实例同卷整体搬移（停写后）时，对于已提交安装，Host 凭原卷号、父目录文件 ID 与扩展名将原安装计划映射至新位置，保留原签名、摘要与物理校验（复制出的新父目录与符号链接一律拒绝；未提交事务仍绑定原路径）。

## 安装事务、冷启动还原与结果查询

- **安装与最终提交**：`extension.apply` 按主体与请求摘要查找已有操作。候选写入暂存目录，排空旧 scope 后交换正式目录与备份。需要即时激活时先等待候选回调返回，再发布 scope，并在同一 SQLite 事务提交安装修订、启用偏好与操作回执。
- **冷启动还原**：按安装登记与未完成的 `extension.apply` 记录核对备份、暂存目录与正式目录。已提交的安装保留正式载荷，未提交的交换恢复原目录并收口回执。
- **操作结果查询**：按已验证主体读取操作回执，区分 `Pending`、`NotExecuted`、`Installed`、`Removed` 与 `OriginalRestored`。

### 插件列表时间

本地插件列表的创建时间与更新时间分别取自首次成功安装与最近一次成功安装/升级的操作受理时间：卸载重装仍保留首次时间，重启、启停或目录刷新均不改写。商店列表按日期排序时，缺少发行日期的条目自动置后。详见[插件目录元数据](../operations/release.md#插件目录元数据)。

当前宿主无法读取某个已安装插件的清单时，插件中心显示「清单不兼容」，保留安装记录和启用偏好。宿主继续启动其余健康插件。持久安装的插件可在列表或详情中卸载，卸载无需连接插件仓库。快速构建覆盖的插件在快速构建输入中管理。

## 首次初始化与目录变更

已装插件的来源、安装操作与启用偏好记录在 `runtime/extensions/registry.json`。Host 同目录原子发布清单，并绑定当前实例和 Windows 用户。数据库重建按清单核对现有插件内容及签名来源，按登记 ID 重建 `runtime/data/plugins/<id>/` 的文档、图片和文档图片关联。自动目录导入在恢复实例上暂停。

Portable 的 `package-info/initial-extensions` 与 Setup 的安装临时输入共用 `InitialExtensionInstaller`：初次校验签名目录与选中包并按摘要持有输入，由 `runtime/initial-extensions.json` 绑定实例、输入与原请求；先安装未登记插件再启用默认偏好（安装阶段不启动插件业务），每个保存前冻结操作 ID 与修订以支持中断续做；完成记录落盘后再清理仍匹配的输入，未知文件保留。初始化完成后普通启动不再读取随包目录，也不重装用户已卸载的默认插件；保留数据重装沿用原状态。本机首次手动打开桌面时可先行浏览主界面，见[入口与可见性](../architecture/desktop-startup.md#入口与可见性)。

目录协调仅在启动、插件中心刷新与显式重激活前触发（无后台目录轮询）：

- 父目录可访问且物理身份未变、单个插件完整目录缺失时，排空资源后由原安装事务登记 `external-removal`。
- 目录存在但文件缺损时保留安装登记并标记异常，本地详情页提供明确卸载入口（无商店信任或文档读取失败仍可操作，卸载时保全当前树并以 `files-changed` 提交）。
- 父目录丢失、不可访问或身份改变时保全全部登记；所有外部移除均保留账号、配置、绑定与历史记录，启动批次汇总异常通过公共 Toast 提醒。

### 本地投放

启动扫描与插件中心「扫描本地目录」共用本机导入入口：对放入的 ZIP、完整解压目录或签名 bundle 执行有界校验，候选只返回清单纯文本摘要。官方 ZIP 须匹配已验信目录的长度、摘要与清单，官方解压目录须搭配同版原 ZIP 核验完整成员；合规签名 bundle 走离线安装流程。非官方候选须采用 `local-<作者>-<名称>` 命名空间（来源冲突拒绝），用户确认绑定操作者、物理/内容身份、实例与修订，并在 `extensionApply` 中冻结授权摘要；若同名解压目录直接占用最终路径，安装计划先保全匹配原树再物化。宿主按安装修订持有树与根目录移动句柄，应用内卸载或升级时排空 scope，保留根独占删权并在原生移动时临时释放成员句柄。

## 运行时激活、证明复用与通用框架直驱

每个 `InstanceLease` 绑定唯一的 `ExtensionActivator` 与 `ResourceLeaseManager`，安装激活、启动激活与重新启用共用同一加载与清理链路（缺少生产信任时标为不可用，绝不回退测试信任根）。退出时先停执行服务与保留进程监视，再撤销 scope 并等待回调与资源排空（清理失败阻止释放 ALC 与包保护句柄，保持隔离）。

- **managed 加载与原生库**：从已验证包解析入口与依赖，SDK 程序集名大小写无关识别并严格核对完整程序集身份（包内副本不可冒充第二份 SDK），仅接受 `Entry(ExtensionActivationContext)` 构造。`managed.nativeLibraries` 仅允许签名 manifest 声明的最多 32 个本包 AMD64 DLL，仅读取 PE 头/导入表校验精确绝对路径与固定系统依赖，拒绝目录内额外 DLL 或跨包同名冲突，按 scope 逆序释放。provider 每次获取与消费前核对完整 `Committed` 证据、安装行、启用偏好与 published registration，禁用立即阻断新准入。
- **运行时消费**：`InstalledExtensionConsumption` 借用当前 scope 与插件资源引用。`InstalledActivation` 按当前安装修订和启用偏好核验调用资格。列表与详情按需读取清单、文档和图标，provider 从已安装成员和原包回执读取声明输入。
- **通用框架直驱**：managed 驱动可声明绑向自身的受限 adapter、compiler 与 execution provider（供 MaaFramework 使用）；data-specialized 仍禁止自引用，MaaEnd 与 MaaStellaSora 保持纯数据包形态。

## 废弃工作目录清理

安装交换提交后清理已知备份与暂存目录。冷启动按安装登记和未完成操作恢复遗留交换。

## 历史包与展开内容退役

归档包与展开载荷由安装记录和当前引用保护。冷启动在恢复完成后回收无引用载荷。

## 编译预览内存预算与验证入口

编译预览的页与索引仅驻留有界内存（最多 8 份、2 分钟过期，替换/取消/释放即回收），预览直接读取所选来源；每次读取仍核验配置 read-set、权限、来源与插件修订。

测试入口：`tests/policy/storage-extensions.json` 与 `core-extensions.json` 登记原生与 Core 策略用例，托管夹具由 `tests/fixtures/ManagedExtension` 实编并核对产物指纹；组件用例、受控执行与完整产品验收各自独立记录。
