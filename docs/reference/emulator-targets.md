# Android 模拟器目标

模拟器目录经自动化配置事务发布。组保存厂商、显示名、备注和顺序，实例保存目录归属、独立显示名和稳定的厂商选择器。Android 脚本通过 `target.android.emulatorInstanceId` 引用已登记实例。删除仍被脚本引用的实例或所属组时，控制面返回 `409 emulator_in_use`，同时向具有读权限的调用方返回最多 50 个引用脚本的 ID 与名称，以及引用脚本总数。

## 发现与登记

- `GET /control/v1/automation` 读取已经登记的 `emulatorGroups`、`emulatorInstances` 及各自修订。
- `POST /control/v1/automation/emulators/discover`、CLI `control emulator-discover --input <file>` 与 MCP `emulator_discover` 执行同一只读发现用例。请求可携带预期目录修订及已授权的根目录 ID。响应按厂商提供已启动或已停止的实例、已知 ADB 端口和诊断。Host 独立确认厂商安装目录、布局及程序签名后才会执行枚举。
- `POST /control/v1/automation/change` 支持登记、编辑和删除组与实例。`mergeEmulators` 按提供者与实例身份合并发现结果，保留已登记的名称、备注和顺序。显式删除的实例须设置 `restoreRemovedEmulators` 才会再次合并。
- `POST /control/v1/automation/reorder` 支持 `emulatorGroup` 和 `emulatorInstance`。实例排序需要指定 `groupId`。
- 手动 ADB 由用户指定端点和可选工具路径，支持本机与远端 IP。未指定工具时，从 `ANDROID_HOME/platform-tools` 或 Host 的 `PATH` 查找 `adb.exe`。登记和移除仅修改 NexusPipeline 目录。导入脚本模板时，已有同一身份的登记及其名称、备注和顺序会被沿用。新增登记包含 ADB 工具时，预览会列出该文件，应用前须选择包含该文件的本机目录，并核对预览时的文件身份与内容。

## 厂商与执行

| 厂商 | 实例定位 | 启停能力 |
|---|---|---|
| MuMu 6.8.8.0 NX | `nx_main/MuMuManager.exe info -v all` 枚举。停止的实例使用 `vms/MuMuPlayer-<Android 版本>-<索引>/configs/vm_config.json` 中的 ADB 转发端口。运行中的实例使用管理器报告的实时环回映射。 | 按索引启动和关闭。 |
| 雷电模拟器 14 | 同一安装中的 `ldconsole.exe list2` 和 `dnplayer.exe` 产品身份，端口为 `5555 + 2 × index`。 | 按索引启动和关闭。 |
| BlueStacks Desktop 16 | 对照引擎机器索引与当前 Windows 用户的访客目录，按访客读取各自的 ADB 配置。 | 接入已启动且已启用环回 ADB 的访客，使用独立的宿主 ADB 服务。 |
| 手动 ADB | 使用登记的端点及工具。 | 接入现有设备。 |

通用脚本支持 Android。专项脚本需要已启用扩展的 manifest 声明 `target.android`。执行计划冻结选定实例、厂商与 ADB 的映像和端点。厂商控制及媒体操作沿用实例代次、租约和进程归属校验。MuMu 执行 ADB 或截图前，Host 通过 `MuMuManager.exe info -v <index>` 核对选中索引的实时环回端口。

`target.android.waitSeconds` 为实例核验、连接、启动及就绪探测设置同一个等待上限。省略或清空 `target.android.package` 时，Host 只核验设备就绪，并按实例能力应用脚本的关闭策略。设置包名时，Host 校验包名、启动对应应用、核验前台应用，并在清理或 Maa 应用控制时校验相同的包名。
