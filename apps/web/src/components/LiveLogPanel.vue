<script setup lang="ts">
import { computed, ref, watch, onBeforeUnmount, nextTick } from 'vue';
import type { LiveLogs, LogIdentity, LogWindow } from '../control/live-logs';
import { LiveLogTail } from '../control/live-log-tail';
import { t, registerMessages } from '../app/locale';
import ScriptLogPanel from './ScriptLogPanel.vue';
import RunMonitorDialog from './RunMonitorDialog.vue';
import { needsLogSeparator, scriptLogRoles, type ScriptLogSelection } from '../control/live-log-tail';

const props = defineProps<{
  subscribe: LiveLogs['subscribe']; identity?: Omit<LogIdentity, 'role'>; roles: readonly string[]; visible: boolean;
}>();
const value = ref<LogWindow>({ text: '', sequence: 0, omitted: false, connected: false });
const expanded = ref(false);
const expandedTarget = ref<HTMLElement>();
const root = ref<HTMLElement>();
const panel = ref<InstanceType<typeof ScriptLogPanel>>();
const roleSelection = ref<ScriptLogSelection>('all');
const inView = ref(false);
const follow = ref(true);
const searching = ref(false);
const searchInput = ref<HTMLInputElement>();
const query = ref('');
const matching = computed(() => {
  const term = query.value.trim().toLowerCase();
  if (!term) return value.value.text;
  return value.value.text.split('\n').filter(line => line.toLowerCase().includes(term)).join('\n');
});
const lineCount = computed(() => matching.value ? (matching.value.trimEnd().match(/\n/g)?.length ?? 0) + 1 : 0);
function toggleSearch() {
  searching.value = !searching.value;
  query.value = '';
  if (searching.value) void nextTick(() => searchInput.value?.focus());
}
let release: (() => void) | undefined;
let observer: IntersectionObserver | undefined;
let selected = '';
let generation = 0;
let renderTimer: ReturnType<typeof setTimeout> | undefined;
const roles = computed(() => scriptLogRoles.filter(role => props.roles.includes(role)));
const selectedRole = computed(() => roleSelection.value !== 'all' && roles.value.includes(roleSelection.value)
  ? roleSelection.value : 'all');
const windows = new Map<string, LogWindow>();
function renderWindow(epoch: number): void {
  renderTimer = undefined;
  if (epoch !== generation || !props.visible || !inView.value) return;
  const ordered = (selectedRole.value === 'all' ? roles.value : [selectedRole.value]).map(key => windows.get(key));
  const tail = new LiveLogTail();
  for (const item of ordered) {
    if (!item?.text) continue;
    if (needsLogSeparator(tail.text, item.text)) tail.append('\n');
    tail.append(item.text);
  }
  value.value = {
    text: tail.text,
    sequence: Math.max(0, ...ordered.map((item) => item?.sequence || 0)),
    omitted: tail.omitted || ordered.some((item) => item?.omitted),
    connected: ordered.some((item) => item?.connected),
    error: ordered.find((item) => item?.error)?.error
  };
  if (follow.value) void nextTick(() => {
    if (epoch !== generation || !props.visible || !inView.value) return;
    const element = panel.value?.viewport;
    if (element) element.scrollTop = element.scrollHeight;
  });
}
registerMessages({
  搜索日志: 'Search logs',
  暂无匹配的日志: 'No matching log lines',
  行日志: 'log lines',
  暂无日志输出: 'No log output',
  放大日志: 'Expand log',
  跟随最新: 'Follow latest',
  较早日志已折叠: 'Earlier log output is folded',
  日志读取失败: 'Unable to read the log'
});

watch(root, (element) => {
  observer?.disconnect();
  if (!element) return;
  observer = new IntersectionObserver((entries) => {
    inView.value = entries.some((entry) => entry.isIntersecting);
  });
  observer.observe(element);
});
watch(
  [() => JSON.stringify(props.identity), () => roles.value.join(), () => props.visible, inView],
  () => {
    const epoch = ++generation;
    clearTimeout(renderTimer); renderTimer = undefined;
    release?.();
    release = undefined;
    const identity = JSON.stringify(props.identity);
    if (identity !== selected) {
      selected = identity;
      windows.clear();
      roleSelection.value = 'all';
      value.value = { text: '', sequence: 0, omitted: false, connected: false };
      follow.value = true;
    }
    if (!props.visible || !inView.value || !props.identity) return;
    if (selectedRole.value === 'all') roleSelection.value = 'all';
    renderTimer = setTimeout(() => renderWindow(epoch), 200);
    const subscriptions = roles.value.map((role) =>
      props.subscribe({ ...props.identity!, role }, (next) => {
        if (epoch !== generation) return;
        const previous = windows.get(role);
        if (!next.connected && !next.text && !next.error && previous) {
          if (!previous.error) return;
          windows.set(role, { ...previous, error: undefined });
        } else windows.set(role, next);
        renderTimer ??= setTimeout(() => renderWindow(epoch), 200);
      })
    );
    release = () => subscriptions.forEach((unsubscribe) => unsubscribe());
  },
  { immediate: true }
);

function selectRole(role: ScriptLogSelection): void {
  if (role === selectedRole.value) return;
  roleSelection.value = role;
  follow.value = true;
  clearTimeout(renderTimer);
  renderWindow(generation);
}
function scroll(): void {
  const element = panel.value?.viewport;
  if (element) follow.value = element.scrollHeight - element.clientHeight - element.scrollTop <= 24;
}
function setFollow(event: Event): void {
  follow.value = (event.target as HTMLInputElement).checked;
  const element = panel.value?.viewport;
  if (element && follow.value) element.scrollTop = element.scrollHeight;
}

watch(() => props.visible, visible => { if (!visible) expanded.value = false; });
watch(expanded, async () => {
  await nextTick();
  const element = panel.value?.viewport;
  if (element && follow.value) element.scrollTop = element.scrollHeight;
});
onBeforeUnmount(() => {
  generation++; clearTimeout(renderTimer);
  release?.();
  observer?.disconnect();
});
</script>

<template>
  <div ref="root" class="run-log-panel">
    <RunMonitorDialog :open="expanded" :title="t('实时日志')" wide @close="expanded = false">
      <div ref="expandedTarget" class="expanded-log" />
    </RunMonitorDialog>
    <Teleport :to="expandedTarget ?? root ?? 'body'" :disabled="!expanded || !expandedTarget">
      <ScriptLogPanel ref="panel" :hide-title="expanded" :title="t('实时日志')" :roles="roles" :selected="selectedRole" live
        @select="selectRole" @scroll="scroll">
        <template #tools>
          <button type="button" class="log-expand" :aria-label="t('搜索日志')" :aria-pressed="searching" @click="toggleSearch">
            <svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true">
              <circle cx="10" cy="10" r="6.5" /><path d="m15 15 6 6" />
            </svg>
          </button>
          <button v-show="!expanded" type="button" class="log-expand" :title="t('放大日志')" :aria-label="t('放大日志')"
            @click="expanded = true">↗</button>
        </template>
        <template v-if="searching" #search>
          <input ref="searchInput" v-model="query" type="search" :placeholder="t('搜索日志')" :aria-label="t('搜索日志')" @keydown.esc.stop="toggleSearch">
        </template>
        <div v-if="value.error" role="status">{{ t('日志读取失败') }} · {{ value.error }}</div>
        <div v-if="!matching && !value.error" class="log-empty">
          <nexus-icon name="file" aria-hidden="true" />{{ t(query.trim() ? '暂无匹配的日志' : '暂无日志输出') }}
        </div>
        <pre v-else><span v-if="value.omitted" class="omitted">{{ t('较早日志已折叠') }}</span>{{ matching }}</pre>
        <template #footer>
          <small>{{ lineCount }} {{ t('行日志') }}</small>
          <label class="follow"><input type="checkbox" :checked="follow" @change="setFollow" />{{ t('跟随最新') }}</label>
        </template>
      </ScriptLogPanel>
    </Teleport>
  </div>
</template>

<style scoped>
.run-log-panel { position: relative; min-width: 0; min-height: 0; }
.expanded-log { min-width: 0; min-height: 0; }
.omitted { display: block; color: var(--muted); }
.follow { display: flex; align-items: center; justify-content: flex-end; gap: 5px; font-size: 11px; cursor: pointer; }
.log-empty { display: flex; gap: 7px; align-items: center; justify-content: center; height: 100%; color: var(--muted); font-size: 13px; }
.follow input { display: block; box-sizing: border-box; appearance: none; width: 28px; height: 16px; min-height: 0; margin: 0; border: 0; padding: 2px; border-radius: 12px; background: var(--border-strong); cursor: pointer; }
.follow input::before { margin: 0; border: 0; transform: none; content: ''; display: block; width: 12px; height: 12px; border-radius: 50%; background: var(--panel); }
.follow input:checked { background: var(--accent); }
.follow input:checked::before { transform: translateX(12px); }
input[type=search] { width: calc(100% - 20px); margin: 4px 10px; min-height: 30px; height: 30px; font-size: 12px; }
.log-expand {
  display: grid; place-items: center; min-height: 28px; min-width: 28px; padding: 0; font-size: 13px; border: 0; background: transparent; box-shadow: none;
}
</style>
