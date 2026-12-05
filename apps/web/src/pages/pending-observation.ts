import { onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { registerMessages, t } from '../app/locale';

export type ObservationState = 'idle' | 'checking' | 'waiting' | 'offline' | 'forbidden';

registerMessages({
  '正在确认…': 'Confirming…', '结果待确认': 'Awaiting confirmation',
  '等待连接，恢复后自动确认。': 'Waiting for a connection. Confirmation will resume automatically.',
  '等待读取权限，恢复后自动确认。': 'Waiting for read access to confirm the result.',
  '正在提交…': 'Submitting…', '提交测试中…': 'Submitting test…', '删除中…': 'Deleting…',
  '正在取消…': 'Cancelling…', '清空中…': 'Clearing…', '正在生成…': 'Generating…',
  '正在重启…': 'Restarting…', '正在应用…': 'Applying…', '正在保存顺序…': 'Saving order…',
  '正在卸载…': 'Uninstalling…', '正在更新…': 'Updating…', '正在安装…': 'Installing…',
  '正在更新页面…': 'Updating view…'
});

export function observationLabel(state: ObservationState): string {
  if (state === 'offline') return t('等待连接，恢复后自动确认。');
  if (state === 'forbidden') return t('等待读取权限，恢复后自动确认。');
  return t(state === 'checking' ? '正在确认…' : '结果待确认');
}

/** Each read observes an existing receipt. Business writes stay in the command that owns them. */
export function usePendingObservation(options: {
  key(): string; visible(): boolean; allowed(): boolean; busy(): boolean;
  read(): Promise<unknown>; event?(): unknown;
}) {
  const state = ref<ObservationState>('idle');
  let timer: ReturnType<typeof setTimeout> | undefined;
  let running = false, disposed = false, attempts = 0, lastRead = 0;
  const delays = [0, 250, 1000, 3000];
  const cancel = () => { clearTimeout(timer); timer = undefined; };
  function refresh(event: boolean): void {
    cancel();
    const id = options.key();
    if (disposed || !id || !options.visible() || document.visibilityState === 'hidden') {
      state.value = 'idle'; return;
    }
    if (!options.allowed()) { state.value = 'forbidden'; return; }
    if (navigator.onLine === false) { state.value = 'offline'; return; }
    if (running || options.busy()) return;
    const delay = delays[attempts] ?? (event ? 1000 : 30000);
    state.value = attempts < delays.length ? 'checking' : 'waiting';
    timer = setTimeout(async () => {
      if (disposed || options.key() !== id || !options.visible() || !options.allowed() ||
          options.busy() || document.visibilityState === 'hidden' || navigator.onLine === false) return;
      running = true;
      attempts++;
      lastRead = Date.now();
      try { await options.read(); }
      // lint-allow: LLM_NO_SILENT_CATCH - Retry the pending operation read at the next scheduled observation without replaying the write.
      catch { /* A failed read leaves the original operation pending for the next observation. */ }
      finally { running = false; refresh(false); }
    }, Math.max(0, lastRead + delay - Date.now()));
  }
  const resume = () => { attempts = 0; lastRead = 0; refresh(false); };
  watch([options.key, options.visible, options.allowed], resume, { immediate: true });
  watch(options.busy, () => refresh(false));
  if (options.event) watch(options.event, () => refresh(true));
  onMounted(() => {
    document.addEventListener('visibilitychange', resume);
    window.addEventListener('online', resume);
    window.addEventListener('offline', resume);
  });
  onBeforeUnmount(() => {
    disposed = true; cancel();
    document.removeEventListener('visibilitychange', resume);
    window.removeEventListener('online', resume);
    window.removeEventListener('offline', resume);
  });
  return state;
}
