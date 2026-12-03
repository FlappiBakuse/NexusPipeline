# NexusPipeline 0.18

面向 Windows 11 x64 的本地自动化管理工具。

通过安装生成的快捷方式，或直接双击 `NexusPipeline.exe` 即可启动，无需弹出命令行窗口；`NexusPipeline.exe` 同时也保留了命令行入口。运行数据默认保存在应用根目录下的 `runtime` 文件夹中，桌面模式与浏览器模式共用同一个实例。程序需要 .NET 10 x64 共享运行时，使用 Setup 安装包时会自动检测所需组件。

双击 `NexusPipeline.update.exe` 可检查、下载、取消或应用更新；更新只替换应用文件，会保留现有运行数据与已安装插件。使用 Setup 安装的版本可通过开始菜单或 `NexusPipeline.uninstall.exe` 卸载，卸载默认保留运行数据。移动、备份或维护安装目录前，请先正常退出当前实例的宿主、桌面窗口、托盘以及所有任务进程。

从 0.17 升级到 0.18 时，请安装到新的空目录中。两代版本使用独立实例，请勿直接复制或原位覆盖旧数据。

软件默认附带「模拟器支持」与「实时截图」两个插件，首次初始化安装完成后会自动清理随包材料；此后所有已安装插件统一存放在 `runtime/extensions` 目录中，其他插件可在「插件中心」按需安装。卸载或重装插件不会删除账号与配置，如需清理数据请在操作时显式选择。

---

Launch NexusPipeline from the installed shortcut or by double-clicking `NexusPipeline.exe`; no console window is required. `NexusPipeline.exe` also retains its command-line entry point. Runtime data is stored in the `runtime` folder under the application root, and desktop and browser modes share the same instance. The application requires the .NET 10 x64 shared runtime; Setup checks for the required components automatically.

Double-click `NexusPipeline.update.exe` to check for, download, cancel, or apply updates. Updates replace application files while preserving runtime data and installed plugins. For Setup installations, open Uninstall from the Start menu or run `NexusPipeline.uninstall.exe`; runtime data is kept by default. Before moving, backing up, or maintaining the installation directory, exit the instance's Host, desktop, tray, and task processes.

When upgrading from 0.17 to 0.18, install into a new empty directory and keep the two generations in separate instances rather than copying or overwriting old data in place.

Emulator Support and Live Screenshot are installed automatically during first-time initialization, and the one-time package inputs are removed once initialization succeeds. All installed plugins are managed under `runtime/extensions`, and additional plugins can be installed from the Plugin Center.
