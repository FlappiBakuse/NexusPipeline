# 前端公共元素与扩展表面

[contracts/ui-elements.json](../../contracts/ui-elements.json) 定义了全部 40 个公共自定义元素（统一使用 `nexus-` 前缀，不注册旧别名），并生成前端 SDK 的属性、事件与运行时元数据。公开标量属性支持 kebab-case attribute 映射且以 DOM property 为先，结构化值（对象、数组、`File` 与秘密）仅通过 property 传递且不反射为 attribute；未知枚举或非法结构直接拒绝，不回退旧协议。程序代码赋值不会触发用户 `change` 事件；密码值只驻留于 property 与表单输入，不反射为 HTML attribute 或表单恢复状态。元素 `connect` 时创建单一 owner 并按需登记监听，`hidden` 仅暂停展示资源而不丢失编辑值，`disconnect` 先 abort 后幂等清理（晚到 cleanup 立即释放）；所有交互元素的 `focus()` 均正确聚焦至内部真实控件，结构元素不抢焦点，通过标准 slot 保留调用方节点并共享主题 CSS 变量。宿主 Vue 仅做属性、事件、slot 与显式可见性适配，页面归属见[前端架构](../architecture/frontend.md)。

## 输入、帮助与表单校验

- **数字与路径控件**：数字控件以标准 `aria-invalid` 暴露非法状态，保留未通过校验的原始输入文本，仅在修正有效后更新 `value` 并派发 `change`；空值时支持显示 `placeholder`（`FormNumber` 转发该属性，已有数值保持显示）。文件选择器显示操作文字与文件名并参与标准必填校验，忽略锚点未移动的延迟滚动事件。`nexus-path-picker.disabled` 同步禁用文本输入、浏览按钮与变更事件；组合输入的焦点与错误描边包裹整个控件及附属按钮。`nexus-range` 拖动时不绘制焦点高亮框，键盘聚焦则保留可见轮廓。
- **帮助气泡（`nexus-tooltip`）**：在字段旁渲染与标签垂直居中的问号按钮，支持点击、`Enter` 或 `Space` 切换，按 `Escape` 或点击外部关闭；气泡优先在问号上方展开，空间不足时置于整个字段下方，始终不遮挡填写与选择区域。非字段锚点支持悬停或键盘聚焦显示补充说明（默认延迟 400 ms，不抢焦点）；常见图标操作保留按钮可访问名称，不堆叠重复名称气泡。描述节点与锚点同根，更新时保留既有错误描述，隐藏/移除/卸载时清理临时状态；关联选择框展开时立即关闭帮助气泡，收起后可重开。Host 通过 `v-help`、插件通过 `frontend-ui` 的 `fieldHelp` 共用该组件，开关卡片在标题下直接展示完整 `description`，帮助内容仅接受纯文本。
- 同级动作使用 `--nx-action-gap`，默认 12 px，窄屏或粗指针下 10 px。相邻动作组之间沿用同一间距，字段到操作区保留独立分组距离。图标按钮用 `--size` 设置真实点击区域，避免缩放。
- 数字输入统一使用 `nexus-number-input`。精细指针的步进位于右侧，上下各 42×19 px。粗指针下减号和加号分列两端，各 48×48 px，与可编辑数值各隔 8 px。调用方负责可用宽度，窄容器应让字段独占一列。边界、步长、只读与校验由同一组件处理。
- **间距、表面与圆角规范**：表单标签与控件间距使用 `--nx-form-label-gap`（6 px），字段栈与多列网格行距使用 `--nx-form-group-gap`（18 px）。`nexus-switch-list` 为直接放入的 `nexus-switch-setting` 统一绘制外框与可见项之间的分隔线。卡片、弹窗与常规控件共用 `--content-card` 底色（`--content-card-soft` 与 `--content-control` 继承同一底色），深浅主题与壁纸透明度由宿主统一解析；带框卡片与控件统一使用 `1px solid var(--nx-color-border)` 与 `var(--nx-surface-shadow)`，无框空态与纯布局区保持平贴。展开卡片的标题与正文共用同一表面；模态弹窗重新计算层级，内部至多一层独立卡片。
- **统一校验拦截**：字段保留原生 `required`、类型与范围约束，空 `title` 边界用于阻断 Chromium 将 `validationMessage` 作为悬停或焦点提示，同时在 `invalid` 事件中取消原生提交气泡（组件标题保留在属性值中，不留会触发原生提示的 HTML `title`）。保存入口统一经 `components/form-validation.ts` 提交可见数字控件并校验全部可编辑可见字段，一次性标出所有无效项、聚焦首项并弹出统一 Toast，修正后清除标记，不在字段下方插入错误文字。

## 选择器、日历与排序交互

`FormSelect`、`FormDate` 与 `FormNumber` 仅做 Vue 适配，底层共用公共控件 owner：

- **大型选择器**：采用 80 项渲染窗口，支持分页、搜索与跨窗口键盘导航；首次输入与输入法（IME）组合期间不清空查询词。
- **日期范围选择**：单入口双月浮层支持预览与应用，取消不提交，外部范围或边界变化时撤销过期预览；相同值重绘保留正在操作的日历，历史页仅在应用完整范围后发起查询。浮层处于有界顶层，支持键盘导航、`Tab` 操作、`Escape` 撤销、焦点移出撤销与焦点恢复，卸载即释放。
- **分页与排序**：分页组件使用有界数字按钮与首尾跳转，总数未知时只展示已知页与下一页。排序在取消、身份集合变化或禁用时不提交重排；禁用排序仅限制拖拽与排序键，不影响卡片内部编辑控件。

## 结构与反馈

- **图标按钮与弹窗**：图标按钮将标准 `aria-pressed` 同步至内部按钮，图标 slot 不拦截指针事件。模态窗口按显式视口宽度与自绘样式渲染（移动端操作按钮高 44 px），遮罩淡入与面板缩放分开计时，面板退场动画结束后才释放原生顶层（隐藏或卸载则立即释放）。`nexus-modal` 的 `title` 插槽支持编辑器面包屑，`title` 属性提供无障碍名称及默认标题，`scrollTop` 读写正文滚动位置；仅右上角关闭按钮触发 `nexus-close`，按 `Escape` 或点击遮罩保持窗口打开（确认框、表单保存与返回上级走各自独立动作）。滚动正文底部保留尾部间距，确保滚至末尾操作区完整可达。
- **定时卡片（`nexus-schedule-card`）**：接收 `itemId`、从 1 开始的 `index`、`expanded`、`weekdays`、`time` 与 `enabled`，供「计划与队列」与「游戏签到」共用内建编辑布局；周期、时间或开关变更触发 `nexus-schedule-change`，删除触发 `actionId="remove"` 的 `nexus-action`，排序交由外层 `nexus-sortable-list`；未传 `index` 时可通过 `summary` 与具名槽自定义内容。
- **圆角、空态、Toast 与滚动条**：独立卡片、模态窗口、内嵌区块与浮层统一 10 px 圆角（`--nx-radius-md` / `--nx-radius-lg`），常规字段与按钮 8 px（`--nx-radius-sm`），紧凑选项与徽标 6 px（`--nx-radius-compact`），胶囊用 `--nx-radius-pill`；组合字段接缝保持直角，焦点与校验轮廓贴合整体外框。其余样式变量（`--nx-modal-title-size`、`--nx-modal-title-line-height`、`--nx-action-height`、`--nx-button-fill`、`--nx-drag-size`、`--nx-button-padding`、`--nx-button-radius` 等）仅调节外观，不改变元素契约。`nexus-empty-state` 默认最小高度 147 px（标题 15 px/700，说明 13 px/400），宿主与插件共用。`nexus-toast` 以手动 popover 位于顶层右下角（模态层变化后自动置顶），不抢焦点且无内部操作按钮；普通提示 4 秒、警告/错误 6 秒淡出（首次安装随附插件的提示持续至就绪，重开草稿提醒仅弹一次），提示消失不影响待确认写入的核对。自绘滚动条仅在滚动期间及停止后 2 秒内显示，悬停或聚焦不延长显示。独立导航扩展拥有完整页头与正文，宿主隐藏自身核心页头目标以避免重复标题。

## 扩展挂载、安全与测试验证

插件中心在 720 px 以下切换为列表/详情双视图；已验证的安装详情同时返回安装修订与原归档摘要，用于识别 `develop` 通道同版本异内容更新（`stable` 通道不将同版摘要差异视为升级）。发行说明 Markdown 经 [Marked](https://marked.js.org/) 渲染并由 [DOMPurify](https://github.com/cure53/DOMPurify) 清洗，禁止注入表单、脚本、样式或宿主标识，外部链接仅允许 HTTP/HTTPS。安装与设置命令在发送前保留原始正文，结果未知时只读核对原操作，不自动重放。

SDK 的 `ExtensionScope` 管理资源与子 scope：停止时先 abort 再按逆序释放，晚到 cleanup 立即执行。前端注册表在 `activate` 完成前暂存 surface、route 与样式，成功后统一公开；失败或停止时撤销全部注册与样式并销毁已挂载子 scope。表面先在断开的独立容器中准备，取消后晚到代码只能操作已撤离容器（注册表是受信插件的生命周期边界，而非脚本安全沙箱）。激活上下文的 `locale` 与 `onLocaleChanged` 推送语言变化（导航标签支持 getter），切换语言仅刷新文案，保留普通输入节点、原始非法文本与焦点，秘密仍按可见性与会话归属清理。

`tests/frontend` 的原生浏览器夹具经公共 SDK 消费同一源码，覆盖属性、事件、slot、主题、焦点、IME、弹窗与整体回滚（测试结果与完整产品集成证据分开记录），并通过 [Electron WebContents](https://www.electronjs.org/docs/latest/api/web-contents) 与 [Chromium DevTools Input 协议](https://chromedevtools.github.io/devtools-protocol/tot/Input/) 验证真实输入法交互，不以合成 DOM 事件代替。
