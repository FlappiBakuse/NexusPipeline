import type { DebugBackup, DebugExecutionOutcome, DebugExecutionSpeed, DebugProfile } from '../control/debug';
import { errorMessage, locale, registerMessages, t } from './locale';

export const debugProfileNames: Record<DebugProfile, string> = {
  off: '真实数据', empty: '模拟空数据', light: '模拟少量数据', heavy: '模拟大量数据'
};

export const debugSpeedLabels: Record<DebugExecutionSpeed, { title: string; description: string }> = {
  instant: { title: '极速 (1.2s / 步)', description: '适合快速验证完成归档与历史刷新' },
  fast: { title: '快速 (3s / 步 · 默认)', description: '兼顾任务树观察、实时截图与效率' },
  realistic: { title: '拟真 (8s / 步)', description: '贴近真实脚本执行节奏' }
};

export const debugOutcomeLabels: Record<DebugExecutionOutcome, string> = {
  seeded: '固定种子确定性样本（稳定覆盖成功/重试/失败/取消）',
  succeed: '全部成功（适合正向主链路验收）',
  retry: '强制触发一次超时重试后恢复成功',
  fail: '触发业务失败与错误日志/截图归档'
};

export const debugCoverage = [
  ['运行计划检查', '分层样本 · 已覆盖'],
  ['任意脚本/队列运行', '实时引擎 · 已覆盖'],
  ['实时日志与画面预览', '动态帧 · 已覆盖'],
  ['插件中心（本地+仓库）', '11 状态 · 零报错'],
  ['模拟器自动发现', '多厂商 · 可登记'],
  ['专项任务配置读写', '联动计划 · 已覆盖'],
  ['通知测试发送与趋势', '离线投递 · 已覆盖'],
  ['设置更新检查/自启', '模拟清单 · 零报错'],
  ['自定义壁纸插件', '内置样例 · 已覆盖'],
  ['签到 / 活动手动刷新', '离线反馈 · 已覆盖']
] as const;

export function debugText(key: string, values: Record<string, string | number>): string {
  const numbers = new Intl.NumberFormat(locale.value);
  return t(key).replace(/\{(\w+)\}/g, (token, field: string) => {
    const value = values[field];
    return typeof value === 'number' ? numbers.format(value) : value ?? token;
  });
}

export function debugBackupDetails(backup: DebugBackup): string {
  return debugText('{accounts} 账号 / {scripts} 脚本 / {bindings} 绑定 / {history} 历史', {
    accounts: backup.accountCount, scripts: backup.scriptCount, bindings: backup.bindingCount, history: backup.historyCount
  });
}

export function debugBackupTime(backup: DebugBackup): string {
  return new Intl.DateTimeFormat(locale.value, { dateStyle: 'medium', timeStyle: 'short' }).format(new Date(backup.createdAt));
}

const debugErrors: Readonly<Record<string, string>> = {
  debug_restart_unconfirmed: '宿主重启结果待确认，请重新检查连接。',
  debug_profile_failed: '应用模拟档位失败，请重试。',
  debug_running_failed: '模拟执行设置更新待确认，请检查当前设置后重试。',
  debug_running_receipt_invalid: '宿主返回的模拟执行设置回执无效，请检查当前设置后重试。',
  debug_disabled: '调试模式已关闭，请重新连接以刷新界面。',
  debug_request_invalid: '请检查调试设置后重试。',
  debug_profile_unchanged: '所选档位已经生效。',
  debug_switch_busy: '宿主正忙或有诊断事项待处理，请检查状态后重试。',
  debug_simulation_required: '切换到模拟数据后再启用模拟运行。'
};

export function debugFeedback(message: string): string {
  return errorMessage(Object.hasOwn(debugErrors, message) ? debugErrors[message]! : message);
}

registerMessages({
  调试模式: 'Debug mode', 真实数据: 'Real data',
  模拟空数据: 'Empty simulation', 模拟少量数据: 'Light simulation', 模拟大量数据: 'Heavy simulation',
  '前端页面验收、多密度数据模拟、运行态与异常提示联调、性能压测':
    'Verify pages, simulate data at several scales, preview running states and alerts, and test performance',
  当前数据源: 'Current data source', 调试工具: 'Debug tools',
  数据档位: 'Data profiles', 执行模拟: 'Execution', 提示预览: 'Alert previews',
  覆盖检查: 'Coverage', 性能调试: 'Performance',
  '选择预设和生成参数。应用后，服务将安全重启。': 'Choose a profile and generation parameters. Applying restarts the Host safely.',
  模拟任务运行中: 'Simulated run active', 模拟任务未启动: 'No active simulated run',
  '查看当前档位下各板块的模拟覆盖状态。': 'Review simulation coverage for the active profile.',
  '{count} 项已覆盖': '{count} areas covered',
  '切换持续提醒，或单次触发一条 Toast。': 'Toggle persistent alerts or trigger a single toast.',
  '单次触发 Toast': 'One-time toasts',
  真实数据已备份: 'Real data backed up', '备份于 {time}': 'Backed up {time}',
  '当前使用真实数据。切换模拟档位时，宿主会保存可复原的真实数据备份。':
    'The Host uses real data and creates a restorable backup when switching to a simulation.',
  '等待宿主提供备份摘要。': 'Waiting for the Host to provide a backup summary.',
  '{accounts} 账号 / {scripts} 脚本 / {bindings} 绑定 / {history} 历史':
    '{accounts} accounts / {scripts} scripts / {bindings} bindings / {history} history records',
  重新生成模拟数据: 'Regenerate simulation data', 复原真实数据: 'Restore real data',
  '关闭模拟并复原真实数据？': 'Turn off simulation and restore real data?',
  复原并安全重启: 'Restore and restart safely',
  复原: 'Restore', 系统提醒: 'System notices', 查看系统诊断: 'View system diagnostics',
  模拟数据档位: 'Simulation profile', '关闭（真实数据）': 'Off (real data)', 生效中: 'Active',
  当前实例数据: 'Current instance data', '0 账号 · 0 脚本 · 0 历史': '0 accounts · 0 scripts · 0 history records',
  '5 账号 · 7 脚本 · 35 历史': '5 accounts · 7 scripts · 35 history records',
  '36 账号 · 30 脚本 · {history} 历史': '36 accounts · 30 scripts · {history} history records',
  大量数据历史规模: 'Heavy simulation history size', 模拟数据种子: 'Simulation seed',
  '600 条历史记录（标准压测 · 60 天）': '600 history records (standard load · 60 days)',
  '2,000 条历史记录（高负载压测 · 90 天）': '2,000 history records (high load · 90 days)',
  '固定基准种子（可复现）': 'Fixed seed (reproducible)', 每次随机生成新种子: 'Generate a new random seed each time',
  '当前种子 {seed}': 'Current seed {seed}',
  '应用所选档位（安全重启）': 'Apply selected profile (safe restart)',
  '所选设置已生效。': 'The selected settings are already active.',
  '将安全重启并复原真实数据。': 'The Host will restart and restore real data.',
  '将安全重启并应用「{profile}」。': 'The Host will restart and apply {profile}.',
  '正在提交模拟档位…': 'Submitting the simulation profile…',
  '宿主正在安全重启，正在重新连接…': 'The Host is restarting safely. Reconnecting…',
  '模拟档位已生效，服务已重新连接。': 'The simulation profile is active and the Host has reconnected.',
  '真实数据已复原，服务已重新连接。': 'Real data has been restored and the Host has reconnected.',
  重新检查连接: 'Check connection again',
  '先重新检查上一次重启的结果。': 'Check the result of the previous restart first.',
  运行状态模拟: 'Running state simulation', 启用模拟运行中状态: 'Simulate an active run',
  实时模拟执行引擎: 'Live simulation engine',
  '运行中心启动的模拟脚本和队列使用以下设置。运行结束后将归档到模拟历史并触发模拟通知。':
    'These settings apply to simulated scripts and queues started in Run center. Completed runs go to simulation history and trigger simulated notifications.',
  '切换到模拟数据档位后可配置执行引擎。': 'Choose a simulation profile to configure the execution engine.',
  步骤推进速率: 'Step pace', 模拟运行结果策略: 'Simulated run outcomes',
  '极速 (1.2s / 步)': 'Instant (1.2s per step)', '适合快速验证完成归档与历史刷新': 'Check archiving and history refresh quickly',
  '快速 (3s / 步 · 默认)': 'Fast (3s per step · default)', '兼顾任务树观察、实时截图与效率': 'Observe the task tree and live screenshots at a steady pace',
  '拟真 (8s / 步)': 'Realistic (8s per step)', '贴近真实脚本执行节奏': 'Match the pace of a real script',
  '固定种子确定性样本（稳定覆盖成功/重试/失败/取消）': 'Seeded samples (success, retry, failure, and cancellation)',
  '全部成功（适合正向主链路验收）': 'All succeed (verify the normal run flow)',
  强制触发一次超时重试后恢复成功: 'Force one timeout, then succeed on retry',
  '触发业务失败与错误日志/截图归档': 'Force a failure and archive error logs and screenshots',
  '快捷启动：多端队列运行中': 'Quick start: multi-device queue', '快捷启动：重试恢复场景': 'Quick start: retry recovery',
  全板块模拟覆盖健康总览: 'Simulation coverage overview',
  空数据档位: 'Empty profile', 切换模拟档位后生效: 'Choose a simulation profile',
  运行计划检查: 'Execution plan inspection', '分层样本 · 已覆盖': 'Tiered samples · covered',
  '任意脚本/队列运行': 'Script and queue runs', '实时引擎 · 已覆盖': 'Live engine · covered',
  实时日志与画面预览: 'Live logs and screen preview', '动态帧 · 已覆盖': 'Dynamic frames · covered',
  '插件中心（本地+仓库）': 'Plugins (local and repository)', '11 状态 · 零报错': '11 states · no errors',
  模拟器自动发现: 'Emulator discovery', '多厂商 · 可登记': 'Multiple vendors · registrable',
  专项任务配置读写: 'Specialized task configuration', '联动计划 · 已覆盖': 'Linked plans · covered',
  通知测试发送与趋势: 'Notification tests and trends', '离线投递 · 已覆盖': 'Offline delivery · covered',
  '设置更新检查/自启': 'Update checks and auto-start', '模拟清单 · 零报错': 'Simulated manifests · no errors',
  自定义壁纸插件: 'Custom wallpaper plugin', '内置样例 · 已覆盖': 'Built-in samples · covered',
  '签到 / 活动手动刷新': 'Check-in and event refresh', '离线反馈 · 已覆盖': 'Offline feedback · covered',
  '切换到任一模拟数据档位后可启用。': 'Choose a simulation profile to enable an active run.',
  '今日概览与运行中心将同步显示模拟任务和实时日志。': 'Overview and Run center show the simulated run and live logs.',
  运行阶段预设: 'Run stage preset', '执行中第 2/4 步': 'Running step 2 of 4',
  重试等待中: 'Waiting to retry', 收尾阶段: 'Finishing', '当前步骤 {step}/{total}': 'Current step {step}/{total}',
  '同步运行 ID': 'Live run ID', 模拟运行进度: 'Simulated run progress',
  异常提示与界面状态预览: 'Alert and interface previews',
  '预览「配置诊断异常」提醒': 'Preview the configuration diagnostics alert',
  '预览「数据库恢复受限」提醒': 'Preview the database recovery alert',
  '在右下角显示提醒，并在设置入口标记异常。': 'Show an alert in the lower-right corner and mark the Settings link.',
  '在右下角和系统诊断中显示数据库恢复受限。': 'Show restricted recovery in the lower-right corner and in System diagnostics.',
  '在系统提醒中显示重启提示，预览期间无法发起重启。': 'Show the restart notice in system alerts with its action disabled.',
  '预览「服务需重启」提示条': 'Preview the service restart banner',
  '触发信息 Toast': 'Show info toast', '触发警告 Toast': 'Show warning toast', '触发错误 Toast': 'Show error toast',
  '这是一条信息 Toast 预览。': 'This is an info toast preview.',
  '这是一条警告 Toast 预览。': 'This is a warning toast preview.',
  '这是一条错误 Toast 预览。': 'This is an error toast preview.',
  配置诊断异常: 'Configuration diagnostics alert', 数据库恢复受限: 'Database recovery restricted',
  预览: 'Preview', 收起: 'Collapse',
  '{count} 项异常提醒（点击展开）': 'Alerts ({count}, expand)',
  '发现配置文件异常，请在系统诊断中查看详细信息。': 'Configuration issues were detected. See System diagnostics for details.',
  '状态数据库已重建，自动调度与通知已暂停，等待确认。':
    'The state database was rebuilt. Automatic scheduling and notifications are paused pending confirmation.',
  前端性能调试: 'Frontend performance', 显示前端性能信息浮标: 'Show frontend performance overlay',
  '采集路由和控制面请求耗时，按需统计 DOM 节点数。': 'Measure route and control API timings and sample the DOM node count.',
  最近路由: 'Last route', 最近控制面请求: 'Last control API request', 当前档位: 'Current profile', 'DOM 节点': 'DOM nodes',
  '宿主重启结果待确认，请重新检查连接。': 'The Host restart is awaiting confirmation. Check the connection again.',
  '应用模拟档位失败，请重试。': 'The simulation profile could not be applied. Try again.',
  '模拟执行设置更新待确认，请检查当前设置后重试。': 'The simulation update is awaiting confirmation. Check the current settings and try again.',
  '宿主返回的模拟执行设置回执无效，请检查当前设置后重试。': 'The Host returned an invalid simulation update receipt. Check the current settings and try again.',
  '调试模式已关闭，请重新连接以刷新界面。': 'Debug mode has been disabled. Reconnect to refresh the interface.',
  '请检查调试设置后重试。': 'Check the debug settings and try again.',
  '所选档位已经生效。': 'The selected profile is already active.',
  '宿主正忙或有诊断事项待处理，请检查状态后重试。': 'The Host is busy or needs attention in System diagnostics. Check its status and try again.',
  '切换到模拟数据后再启用模拟运行。': 'Switch to simulated data before enabling a simulated run.'
});
