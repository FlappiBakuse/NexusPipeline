import type { DebugBackup, DebugProfile } from '../control/debug';
import { errorMessage, locale, registerMessages, t } from './locale';

export const debugProfileNames: Record<DebugProfile, string> = {
  off: '真实数据', empty: '模拟空数据', light: '模拟少量数据', heavy: '模拟大量数据'
};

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
  debug_running_failed: '模拟运行状态更新待确认，请检查当前阶段后重试。',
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
  真实数据保护与当前数据源: 'Real data protection and current source',
  真实数据已备份: 'Real data backed up', '备份于 {time}': 'Backed up {time}',
  '当前使用真实数据。切换模拟档位时，宿主会保存可复原的真实数据备份。':
    'The Host uses real data and creates a restorable backup when switching to a simulation.',
  '等待宿主提供备份摘要。': 'Waiting for the Host to provide a backup summary.',
  '{accounts} 账号 / {scripts} 脚本 / {bindings} 绑定 / {history} 历史':
    '{accounts} accounts / {scripts} scripts / {bindings} bindings / {history} history records',
  重新生成当前模拟数据: 'Regenerate current simulation', 关闭模拟并复原真实数据: 'Turn off simulation and restore real data',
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
  '模拟运行状态更新待确认，请检查当前阶段后重试。': 'The active run update could not be confirmed. Check the current stage and try again.',
  '调试模式已关闭，请重新连接以刷新界面。': 'Debug mode has been disabled. Reconnect to refresh the interface.',
  '请检查调试设置后重试。': 'Check the debug settings and try again.',
  '所选档位已经生效。': 'The selected profile is already active.',
  '宿主正忙或有诊断事项待处理，请检查状态后重试。': 'The Host is busy or needs attention in System diagnostics. Check its status and try again.',
  '切换到模拟数据后再启用模拟运行。': 'Switch to simulated data before enabling a simulated run.'
});
