<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue';
import type { AppStore } from '../app/store';
import { objectValue, stringValue } from '../control/client';
import { CompletionCommands } from './completion-commands';
import { t } from '../app/locale';
const props = defineProps<{ store: AppStore; visible: boolean }>();
const instance = props.store.state.capabilities?.instanceId;
type Completion = {
  operationId: string | null;
  action: string | null;
  phase: string | null;
  notBeforeUtc: string | null;
  serverTimeUtc: string;
  canCancel: boolean;
  failureCode: string | null;
};
const completion = ref<Completion | null>(null);
const completionError = ref('');
const commands = new CompletionCommands(props.store);
const cancellationPending = computed(() => commands.state.pending);
const cancelling = computed(() => commands.state.busy);
const now = ref(Date.now());
const clockOffset = ref(0);
const secondsLeft = computed(() =>
  completion.value?.notBeforeUtc
    ? Math.max(
        0,
        Math.ceil((Date.parse(completion.value.notBeforeUtc) - now.value - clockOffset.value) / 1000)
      )
    : 0
);
const actionLabels: Record<string, string> = {
  Shutdown: '关机',
  Hibernate: '休眠',
  Restart: '重启',
  Exit: '退出 Host'
};
const actionName = computed(
  () => actionLabels[completion.value?.action || ''] || completion.value?.action || '系统操作'
);
const phaseLabels: Record<string, string> = {
  Prepared: '准备中',
  Countdown: '倒计时',
  Entered: '已进入',
  Accepted: '已受理',
  Cancelled: '已取消',
  Failed: '失败',
  Unknown: '结果未知'
};
const phaseName = computed(
  () => phaseLabels[completion.value?.phase || ''] || completion.value?.phase || '待处理'
);
let completionOwner: AbortController | undefined;
let refreshTimer: ReturnType<typeof setTimeout> | undefined;
let lastReadAt = -Infinity;
async function readCompletion(): Promise<boolean> {
  completionOwner?.abort();
  if (
    !props.visible ||
    instance !== props.store.state.capabilities?.instanceId ||
    !props.store.can('control.status.read')
  )
    return false;
  clearTimeout(refreshTimer); refreshTimer = undefined;
  lastReadAt = Date.now();
  const owner = new AbortController();
  completionOwner = owner;
  try {
    const row = await props.store.client.read('/control/v1/completion/pending', objectValue, owner.signal);
    owner.signal.throwIfAborted();
    if (instance !== props.store.state.capabilities?.instanceId) return false;
    clockOffset.value = Date.parse(stringValue(row.serverTimeUtc)) - Date.now();
    completion.value = {
      operationId: row.operationId == null ? null : stringValue(row.operationId),
      action: row.action == null ? null : stringValue(row.action),
      phase: row.phase == null ? null : stringValue(row.phase),
      notBeforeUtc: row.notBeforeUtc == null ? null : stringValue(row.notBeforeUtc),
      serverTimeUtc: stringValue(row.serverTimeUtc),
      canCancel: row.canCancel === true,
      failureCode: row.failureCode == null ? null : stringValue(row.failureCode)
    };
    completionError.value = '';
    commands.observe(completion.value.operationId, completion.value.phase);
    return true;
  } catch (reason) {
    if (!owner.signal.aborted) {
      completionError.value = reason instanceof Error ? reason.message : '系统操作状态不可用。';
    }
    return false;
  }
}
async function cancelCompletion(): Promise<void> {
  const id = completion.value?.operationId;
  if (
    !id ||
    cancelling.value ||
    cancellationPending.value ||
    !completion.value?.canCancel ||
    !props.store.can('completion.local')
  )
    return;
  if (await commands.cancel(id)) await readCompletion();
  else
    completionError.value = cancellationPending.value
      ? '取消结果待确认，页面将自动更新。'
      : commands.state.error;
}

let clock: ReturnType<typeof setTimeout> | undefined;
let polling: ReturnType<typeof setInterval> | undefined;
function updateClock(): void {
  clearTimeout(clock);
  if (!props.visible || document.hidden) return;
  now.value = Date.now();
  const remaining = Date.parse(completion.value?.notBeforeUtc ?? '') - now.value - clockOffset.value;
  if (remaining > 0) clock = setTimeout(updateClock, remaining % 1000 || 1000);
}
watch([() => props.visible, () => completion.value?.notBeforeUtc, clockOffset], updateClock);
document.addEventListener('visibilitychange', updateClock);
watch(
  () => props.visible,
  (visible) => {
    clearInterval(polling);
    clearTimeout(refreshTimer); refreshTimer = undefined;
    completionOwner?.abort();
    if (!visible) return;
    now.value = Date.now();
    void readCompletion();
  },
  { immediate: true }
);
watch(
  [() => props.visible, () => completion.value?.operationId, () => completion.value?.notBeforeUtc,
    () => completionError.value],
  ([visible, operation, , error]) => {
    clearInterval(polling); polling = undefined;
    if (!visible || (!operation && !error)) return;
    // lint-allow: PERF_NO_FRONTEND_POLLING - reconcile pending completion and read failures when event delivery stalls, only while the notice is active
    polling = setInterval(() => { void readCompletion(); }, 5000);
  }
);
watch(
  () => props.store.state.events,
  () => {
    if (!props.visible || refreshTimer !== undefined) return;
    const delay = Math.min(5000, Math.max(0, 5000 - (Date.now() - lastReadAt)));
    if (!delay) { void readCompletion(); return; }
    refreshTimer = setTimeout(() => { refreshTimer = undefined; void readCompletion(); }, delay);
  }
);
onBeforeUnmount(() => {
  document.removeEventListener('visibilitychange', updateClock);
  clearTimeout(clock);
  clearInterval(polling);
  clearTimeout(refreshTimer);
  completionOwner?.abort();
});
</script>
<template>
  <section v-if="completion?.operationId" class="completion" role="status" aria-live="polite">
    <h2>{{ t('待执行系统操作') }}</h2>
    <p>
      {{ t(actionName) }} · {{ t(phaseName) }}
      <template v-if="completion.notBeforeUtc">· {{ secondsLeft }} {{ t('秒后执行') }}</template>
    </p>
    <p v-if="completion.failureCode">{{ completion.failureCode }}</p>
    <button
      v-if="completion.canCancel && store.can('completion.local')"
      :aria-busy="cancelling" :disabled="cancelling || !!cancellationPending"
      @click="cancelCompletion"
    >
      {{ t(cancelling ? '正在取消…' : cancellationPending ? '结果待确认' : '取消系统操作') }}
    </button>
  </section>
  <nexus-toast v-if="visible && completionError" :tone="cancellationPending ? 'warning' : 'danger'"
    :message.prop="t(completionError)" />
</template>
<style scoped>
.completion {
  display: grid;
  gap: 10px;
  padding: 18px;
  border: 1px solid var(--warn);
  border-radius: var(--nx-radius-md);
  background: var(--panel);
}
.completion h2,
.completion p {
  margin: 0;
}
</style>
