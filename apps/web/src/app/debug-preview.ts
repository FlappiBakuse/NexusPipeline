import { shallowReactive } from 'vue';
import type { StorageStatus } from '../control/models';

export type DebugPreview = 'configuration' | 'recovery' | 'restart';
export const diagnosticWarnings = ['configuration', 'recovery'] as const;
export type DiagnosticWarning = typeof diagnosticWarnings[number];
export type DebugPreviewFlags = Record<DebugPreview, boolean>;
export type DebugToastTone = 'info' | 'warning' | 'danger';
type Warning = 'real' | 'preview' | null;

export const diagnosticWarningCopy = {
  configuration: { id: 'configuration', title: '预览「配置诊断异常」提醒', warning: '配置诊断异常',
    description: '在右下角显示提醒，并在设置入口标记异常。',
    message: '发现配置文件异常，请在系统诊断中查看详细信息。' },
  recovery: { id: 'recovery', title: '预览「数据库恢复受限」提醒', warning: '数据库恢复受限',
    description: '在右下角和系统诊断中显示数据库恢复受限。',
    message: '状态数据库已重建，自动调度与通知已暂停，等待确认。' }
} as const;

export const debugPreviewOptions = [
  ...Object.values(diagnosticWarningCopy),
  { id: 'restart', title: '预览「服务需重启」提示条',
    description: '在系统提醒中显示重启提示，预览期间无法发起重启。' }
] as const;

export const debugToastOptions = [
  { tone: 'info', label: '触发信息 Toast', message: '这是一条信息 Toast 预览。' },
  { tone: 'warning', label: '触发警告 Toast', message: '这是一条警告 Toast 预览。' },
  { tone: 'danger', label: '触发错误 Toast', message: '这是一条错误 Toast 预览。' }
] as const;

export function debugPreviews(flags: Readonly<DebugPreviewFlags>, allowed: boolean,
  storage: Pick<StorageStatus, 'mode' | 'diagnostics'> | undefined,
  restartReasons: readonly string[] | undefined): Record<DebugPreview, Warning> {
  const warning = (key: DebugPreview, real: boolean): Warning => real ? 'real' : allowed && flags[key] ? 'preview' : null;
  return { configuration: warning('configuration', storage?.mode === 'repair' || !!storage?.diagnostics.length),
    recovery: warning('recovery', storage?.mode === 'recovery'), restart: warning('restart', !!restartReasons?.length) };
}

export function debugDiagnosticPreviews(warnings: Readonly<Record<DebugPreview, Warning>>): DiagnosticWarning[] {
  return diagnosticWarnings.filter(kind => warnings[kind] === 'preview');
}

export function createDebugPreview() {
  const state = shallowReactive({ configuration: false, recovery: false, restart: false,
    toast: null as { id: number; tone: DebugToastTone; message: string } | null });
  let id = 0;
  return {
    state,
    toggle: (key: DebugPreview, enabled: boolean) => { state[key] = enabled; },
    showToast: (tone: DebugToastTone) => {
      const item = debugToastOptions.find(option => option.tone === tone)!;
      state.toast = { id: ++id, tone, message: item.message };
    },
    dismissToast: () => { state.toast = null; },
    reset: () => { state.configuration = state.recovery = state.restart = false; state.toast = null; }
  };
}
