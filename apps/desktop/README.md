# Electron 桌面模块

`main.cjs` 负责组合桌面主窗口、系统托盘与受限原生桥；Host 则通过当前实例的签名会话向桌面端提供有限的原生能力。Electron 窗口直接从 Host 回环地址加载与浏览器端一致的 Web 产物。

| 主题 | 权威文档 |
|---|---|
| GUI 入口、启动进度、托盘与可见性 | [桌面启动](../../docs/architecture/desktop-startup.md) |
| 真实 TCP 身份、签名、退出与维护许可 | [桌面授权](../../docs/reference/desktop-authorization.md) |
| 草稿与界面会话结束 | [Web 状态](../../docs/reference/frontend-state.md#编辑草稿) |
| 验证参数、Node 与原生浏览器夹具 | [前端验证](../../docs/development/frontend-testing.md) |
| 生产桌面选型背景 | [Electron 决策](../../docs/decisions/desktop-shell.md) |

## 装配方式

桌面运行时来自 [runtime-lock.json](runtime-lock.json) 锁定的官方 Electron ZIP 归档。ASAR 归档由锁定的官方打包器生成，构建依赖在仓外工作区准备，不通过 `npm` 安装 Electron 运行时。

在仓库根目录执行以下命令进行单独装配：

```text
python -B tooling/nexus.py desktop-bundle --runtime-archive <锁定官方ZIP绝对路径> --output <仓外桌面目录>
```

工具会校验归档本身、完整成员列表、源码以及 SHA-256 完整性，并输出装配回执；遇到未知成员或字节不一致时直接拒绝。构建完整软件请见[完整软件命令](../../docs/reference/commands.md#完整软件)；单独桌面 bundle 的受控夹具验收范围须另行记录。

退出准备阶段，`nexusDesktopChannel.prepareExit` 返回 `ready` 或 `pending-writes`。普通草稿会随成功退出、页面重载或桌面/轻量模式切换结束；准备失败则保留原内容。10 秒准备时限、Host 签名退出许可与托盘动作锁规则统一由[桌面授权](../../docs/reference/desktop-authorization.md#退出与维护许可)维护。

Renderer 进程不具备 Node.js 或任意命令执行权限。原生保存选择器仅授权当前绑定文档所选定的准确文件；日志采用流式写入，取消保存时不会写出日志字节。界面语言、窗口位置、运行模式与资源释放均由各自生产代码 owner 维护。
