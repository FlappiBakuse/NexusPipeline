# 判定脚本

自定义判定脚本支持两种语言入口：JavaScript 定义 `nexusJudge(input)`，Python 定义 `nexus_judge(input)`。返回对象须包含 `outcome` 与 `reason`：`outcome` 取值为 `unverified`、`succeeded`、`partial` 或 `failed`；除 `unverified` 外均须提供非空 `reason`（上限 4,096 字符）。

每次调用归属当前 attempt、步骤、Core owner 与调用代次；父进程持久保存不可变输入与响应，历史读取只校验已存内容与绑定，绝不重新执行脚本。每次 JavaScript 调用使用全新引擎实例，每次 Python 调用启动单独受理的新解释器进程；取消时先停止完整进程族并收拢 IPC，之后才允许还原配置。判定与截图 broker 的冻结运行依赖上限为 512 个文件（覆盖自包含 Host 的共享框架闭包），计划与 worker 共用该上限，每个文件均校验路径、物理身份、大小与摘要，超限在准入前拒绝。

## JavaScript 文件函数

`nexus.files` 向 JavaScript 判定脚本提供以下受限文件门面（参数与返回值均为原生 JS 值）：

| 函数 | 行为 |
|---|---|
| `readText(path)` | 读取脚本目录或本次绑定配置范围内的 UTF-8 文本（识别 BOM），不存在、不可读或越权返回 `null` |
| `writeText(relativePath, text)` | 在脚本目录内写入 UTF-8 文本（可创建子目录），返回是否完成 |
| `list()` | 返回本次输入已采样的文件元数据数组（每项含 `root`、`path`、`absolutePath`） |

安全与容量约束：

- 相对路径统一使用 `/`；`writeText` 拒绝绝对路径、设备路径、NTFS 数据流及 `.`/`..` 段，且配置范围始终只读（即便配置文件位于脚本目录内）。`readText` 接受允许范围内的绝对路径或相对脚本目录路径。
- 单次读或写上限 2 MiB；超限写入在创建或截断目标文件前直接拒绝。
- 文件访问核对真实物理身份、目录租约与物理资源键，拒绝符号链接（reparse point）与多硬链接文件。写入失败可能已修改脚本目录文件，任务恢复不会将用户脚本副作用视为无副作用。
- `list()` 返回的是采样视图副本，修改数组不影响宿主元数据，也不会重新枚举目录。Python 判定脚本的直接文件操作由脚本自行执行，不经过此门面。

示例：

```javascript
function nexusJudge(input) {
  const text = nexus.files.readText('result.txt');
  return {
    outcome: text === 'done' ? 'succeeded' : 'unverified',
    reason: text === 'done' ? '结果文件已确认' : ''
  };
}
```

完整运行、文件日志、游戏与模拟器集成仍须按执行任务验收门槛验证，独立 worker 用例不替代完整产品验收。

## 控制台诊断输出

JavaScript 提供 `console.log` / `info` / `warn` / `error` / `debug`（以空格拼接参数的字符串表示），Python 捕获当次执行的 `stdout` 与 `stderr`（分别记为 `log` 与 `error` 文本段）。这些输出仅作为当次调用的响应诊断证据，不参与业务结果解析，最终结论仍须由判定函数返回。

单次调用的诊断文本上限为 16 KiB UTF-8、128 段，超限使本次判定返回执行故障而不补业务成功。单次响应上限 128 KiB；输入、含诊断的响应及探测记录共同计入每步骤 64 MiB 证据预算，周期性调用会为最终一次调用预留空间。历史页面的诊断展示与统一脱敏由 Records 负责接入。

## 进程与窗口探测

JavaScript 与 Python 均提供 `nexus.probes.processes(options)` 与 `nexus.probes.windows(options)`（省略 `options` 等同空对象，拒绝未声明字段或非法类型）：

- **进程探测**：支持正整数 `pid` 与字符串 `nameContains`（最长 256 字符、忽略大小写），返回 `{ processes, truncated }`，每项含 `pid`、`ppid`、`name` 与可空 `startTimeUtc`，最多返回 2,048 项。
- **窗口探测**：支持正整数 `pid` 与字符串 `titleContains`（最长 256 字符、忽略大小写），返回 `{ windows, truncated }`，每项含十进制字符串 `hwnd`、`pid`、`name`、`title`（最长 256 字符）与 `foreground`，最多返回 512 个可见顶层窗口。

每次判定最多发起 16 次探测，普通进程/窗口帧上限 2 MiB，父进程按本代输入与剩余步骤预算分配最多 16 MiB 观察额度（计入 64 MiB 步骤证据预算）。无效选项、快照失败或额度耗尽均产生探测故障，未捕获故障使本次判定无业务结论。探测结果属于瞬时易变观察，不可充当进程停止、保留游戏或恢复配置的拥有权凭证；取消后的迟到观察不授权结果，历史读取仅核验已存记录。

## HTTP GET 探测

两种语言均提供 `nexus.probes.httpGet({ url, timeoutMs, maxBytes })`：

- **请求约束**：`url` 仅接受 HTTP/HTTPS（最长 2,048 字符，禁止用户信息、片段、控制字符及未声明选项）。超时默认 10 秒、上限 15 秒，正文默认与上限均为 2 MiB（数值钳制在 `1` 至上限之间）。请求使用冻结的宿主代理设置与不透明密码引用，回环地址逐跳绕过代理；启用系统 TLS 校验、最多 50 次自动重定向、单次请求 Cookie 与 gzip/deflate 解压。
- **响应与预算**：返回 `{ ok, status, body, truncated, error }`。正文在解压后按字节上限截断并以 UTF-8 替换非法字节（仅在额外读到 1 字节时标记 `truncated`）；非 2xx 状态仍保留状态码与正文；传输错误返回 `network_error`，超时返回 `timeout`，父取消立即中断。HTTP 探测不会自动产生业务成功。经 JSON 转义后的 HTTP 正文可使用最高 16 MiB 的专用私有帧（普通帧维持原限额），输入与探测帧按每块 ≤ 1 MiB 写入不可变内容块（计划元数据仍 ≤ 2 MiB），全部计入步骤证据预算并为最终调用预留空间。历史重放仅核验已存帧与内容块引用，不重新发网。
