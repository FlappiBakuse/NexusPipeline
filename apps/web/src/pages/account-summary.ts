import { onBeforeUnmount, reactive, watch } from 'vue';
import type { AutomationStore } from '../app/store';
import { accountSummaries, type AccountSummary } from '../control/automation';

export function useAccountSummaries(store: AutomationStore, visible: () => boolean) {
  const state = reactive({ items: new Map<string, AccountSummary>(), now: Date.now(), error: '', busy: false });
  let owner: AbortController | undefined;
  let again = false;
  const expired = new Set<string>();
  const allowed = () => ['automation.read', 'control.status.read', 'records.read', 'scheduling.read'].every(store.can);
  const awake = () => visible() && document.visibilityState === 'visible';
  async function refresh(): Promise<void> {
    if (!awake() || !allowed()) return;
    if (owner) { again = true; return; }
    const operation = new AbortController(); owner = operation; state.busy = true;
    const instance = store.state.capabilities?.instanceId;
    const catalog = store.state.automation;
    if (!catalog) { owner = undefined; state.busy = false; return; }
    try {
      const response = await store.client.read('/control/v1/automation/users/summary',
        value => accountSummaries(value, catalog.bundle.users.map(user => user.id)), operation.signal);
      if (operation.signal.aborted || !awake() || store.state.capabilities?.instanceId !== instance ||
          response.catalogRevision !== store.state.automation?.catalogRevision) return;
      state.items = new Map(response.items.map(item => [item.userId, item])); state.error = '';
      const identities = new Set(response.items.map(identity));
      for (const value of expired) if (!identities.has(value)) expired.delete(value);
      countdown.update(true);
    } catch (error) {
      if (!operation.signal.aborted) state.error = error instanceof Error ? error.message : '账号摘要读取失败。';
    } finally {
      if (owner === operation) { owner = undefined; state.busy = false; }
      if (again && !operation.signal.aborted) { again = false; void refresh(); }
    }
  }
  const identity = (item: AccountSummary) => [item.userId, item.queueId, item.nextRunAt].join('/');
  const countdown = accountCountdown(() => awake() && allowed(), refreshDue => {
    state.now = Date.now();
    let due = false, next = Infinity;
    for (const item of state.items.values()) {
      if (!item.nextRunAt || expired.has(identity(item))) continue;
      const remaining = Date.parse(item.nextRunAt) - state.now;
      if (remaining <= 0) { expired.add(identity(item)); due = true; }
      else next = Math.min(next, remaining);
    }
    if (due && refreshDue) void refresh();
    if (Number.isFinite(next)) return Math.min(next, next <= 30_000 ? 1000 : 10_000);
  }, setTimeout, clearTimeout);
  function stop(): void {
    owner?.abort(); owner = undefined; again = false; state.busy = false;
    countdown.stop();
  }
  function update() {
    if (!awake()) { stop(); return; }
    if (!allowed()) { stop(); state.items.clear(); state.error = '账号摘要不可读取；缺少所需权限。'; return; }
    countdown.update(false); void refresh();
  }
  watch([visible, () => store.state.capabilities, () => store.state.automation?.catalogRevision,
    () => store.state.eventStreamId, () => store.state.events?.attempts, () => store.state.events?.completedRuns,
    () => store.state.events?.settingsRevision, () => store.state.events?.executionRevision], update, { immediate: true });
  document.addEventListener('visibilitychange', update);
  onBeforeUnmount(() => { document.removeEventListener('visibilitychange', update); stop(); });
  return state;
}

export function accountCountdown<T>(visible: () => boolean, tick: (refreshDue: boolean) => number | undefined,
  schedule: (callback: () => void, delay: number) => T, unschedule: (timer: T) => void) {
  let timer: { id: T } | undefined;
  function stop() {
    if (timer) unschedule(timer.id);
    timer = undefined;
  }
  function update(refreshDue: boolean) {
    stop();
    if (!visible()) return;
    const delay = tick(refreshDue);
    if (delay === undefined) return;
    const entry = { id: schedule(() => { if (timer === entry) update(true); }, delay) };
    timer = entry;
  }
  return { update, stop };
}
