<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { abortable } from '../control/control-reads';
import type { LiveScreenshot, ScreenshotState } from '../control/live-screenshot';
import { locale, registerMessages, t } from '../app/locale';
import RunMonitorDialog from './RunMonitorDialog.vue';

const props = defineProps<{ visible: boolean; allowed: boolean; read: (signal: AbortSignal) => Promise<LiveScreenshot> }>();
const root = ref<HTMLElement>();
const inView = ref(false);
const foreground = ref(!document.hidden);
const paused = ref(false);
const busy = ref(false);
const expanded = ref(false);
const frame = ref<{ url: string; capturedAt: string; source: 'pc_game' | 'emulator' | null }>();
const state = ref<ScreenshotState>('waiting_run');
const mountedView = computed(() => props.visible && props.allowed && foreground.value);
const active = computed(() => mountedView.value && inView.value && !paused.value);
let observer: IntersectionObserver;
let request: AbortController | undefined;
let timer: ReturnType<typeof setTimeout> | undefined;
let disposed = false;
const messages: Record<ScreenshotState, string> = {
  waiting_run: '等待任务画面',
  waiting_for_game: '正在等待游戏窗口…',
  window_not_ready: '正在等待游戏窗口…',
  emulator_not_ready: '正在等待模拟器画面…',
  unavailable: '暂时无法获取游戏窗口画面'
};
const source = computed(() => frame.value?.source === 'pc_game' ? 'PC 游戏' :
  frame.value?.source === 'emulator' ? '模拟器' : '等待');
const captureTime = computed(() => frame.value
  ? new Intl.DateTimeFormat(locale.value, { timeStyle: 'short', hour12: false }).format(new Date(frame.value.capturedAt)) : '');
const placeholder = computed(() => t(!props.allowed ? '等待任务画面' : paused.value ? '已暂停' : messages[state.value]));

registerMessages({
  实时画面: 'Live screenshot',
  放大实时画面: 'Expand live screenshot',
  立即刷新: 'Refresh now',
  暂停预览: 'Pause preview',
  继续预览: 'Resume preview',
  已暂停: 'Paused',
  等待任务画面: 'Waiting for the running task',
  '正在等待游戏窗口…': 'Waiting for the game window…',
  '正在等待模拟器画面…': 'Waiting for the emulator display…',
  暂时无法获取游戏窗口画面: 'The live screenshot is temporarily unavailable',
  当前游戏画面: 'Current game screenshot',
  'PC 游戏': 'PC game',
  最近更新: 'Last updated',
  等待: 'Waiting'
});

function clearFrame(): void {
  if (frame.value) URL.revokeObjectURL(frame.value.url);
  frame.value = undefined;
}

async function poll(): Promise<void> {
  if (!active.value || request || disposed) return;
  clearTimeout(timer);
  const owner = new AbortController();
  request = owner;
  busy.value = true;
  let candidate: string | undefined;
  try {
    const result = await props.read(owner.signal);
    if (result.state === 'ready') {
      try {
        owner.signal.throwIfAborted();
        candidate = URL.createObjectURL(result.image.blob);
        const decoded = new Image();
        decoded.src = candidate;
        await abortable(decoded.decode(), owner.signal);
        if (decoded.naturalWidth !== result.image.width || decoded.naturalHeight !== result.image.height)
          throw new Error('media_preview_dimensions_invalid');
        owner.signal.throwIfAborted();
        clearFrame();
        frame.value = { url: candidate, capturedAt: result.capturedAt, source: result.source };
        candidate = undefined;
      } finally { result.image.release(); }
    } else if (!owner.signal.aborted) {
      clearFrame();
      state.value = result.state;
    }
  } catch {
    if (!owner.signal.aborted) {
      clearFrame();
      state.value = 'unavailable';
    }
  } finally {
    if (candidate) URL.revokeObjectURL(candidate);
    request = undefined;
    busy.value = false;
    if (active.value && !disposed) timer = setTimeout(() => void poll(), owner.signal.aborted ? 0 : 5000);
  }
}

function stopPolling(): void {
  clearTimeout(timer);
  request?.abort();
}

function visibilityChanged(): void { foreground.value = !document.hidden; }
watch(active, value => { if (value) void poll(); else stopPolling(); }, { flush: 'sync' });
watch(mountedView, value => {
  if (value) return;
  expanded.value = false;
  clearFrame();
  state.value = 'waiting_run';
}, { flush: 'sync' });
onMounted(() => {
  observer = new IntersectionObserver(entries => { inView.value = entries.some(entry => entry.isIntersecting); });
  observer.observe(root.value!);
  document.addEventListener('visibilitychange', visibilityChanged);
});
onBeforeUnmount(() => {
  disposed = true;
  observer.disconnect();
  document.removeEventListener('visibilitychange', visibilityChanged);
  stopPolling();
  clearFrame();
});
</script>

<template>
  <section ref="root" class="screenshot-panel" :aria-label="t('实时画面')" :data-paused="paused">
    <img v-if="frame" class="screenshot-image" :src="frame.url" :alt="t('当前游戏画面')" />
    <div v-if="!frame || paused" class="screenshot-state" :title="placeholder">
      <span aria-hidden="true">{{ paused ? 'Ⅱ' : '◌' }}</span>
      <span class="screenshot-status" role="status">{{ placeholder }}</span>
    </div>
    <div class="screenshot-actions">
      <nexus-icon-button icon="refresh" :label="t('立即刷新')" :disabled.prop="busy || !active" @click="poll" />
      <nexus-icon-button :icon="paused ? 'dispatch' : 'pause'" :label="t(paused ? '继续预览' : '暂停预览')"
        :disabled.prop="!allowed" @click="paused = !paused" />
      <nexus-icon-button :label="t('放大实时画面')" :disabled.prop="!frame" @click="expanded = true">
        <svg slot="icon" viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="1.8" aria-hidden="true">
          <path d="M14 4h6v6M10 20H4v-6" />
        </svg>
      </nexus-icon-button>
    </div>
    <RunMonitorDialog v-if="expanded" :open="expanded" :title="t('实时画面')" @close="expanded = false">
      <div class="expanded-image">
        <img v-if="frame" :src="frame.url" :alt="t('当前游戏画面')" />
        <span v-else role="status">{{ placeholder }}</span>
      </div>
      <template #footer><span class="capture-details">
        {{ captureTime ? t(source) + ' · ' + t('最近更新') + ' ' + captureTime : '' }}
      </span></template>
    </RunMonitorDialog>
  </section>
</template>

<style scoped>
.screenshot-panel {
  position: relative;
  display: grid;
  place-items: center;
  min-width: 0;
  min-height: 0;
  border: 0;
  border-radius: var(--nx-radius-md);
  overflow: clip;
  background: var(--nx-capture-background);
  color: var(--nx-capture-foreground);
}
.screenshot-actions {
  display: flex; position: absolute; inset: 4px 4px auto auto;
  color: var(--nx-capture-foreground); filter: drop-shadow(0 1px 2px var(--nx-capture-shadow));
}
.screenshot-actions nexus-icon-button {
  --size: var(--nx-action-height, 28px); --nx-icon-border: transparent; --nx-surface-shadow: none; --nx-color-text: var(--nx-capture-foreground);
}
.screenshot-state { position: relative; display: grid; place-items: center; color: var(--nx-capture-foreground); }
.screenshot-status { position: absolute; width: 1px; height: 1px; overflow: hidden; clip-path: inset(50%); white-space: nowrap; }
.screenshot-image { position: absolute; inset: 0; width: 100%; height: 100%; object-fit: contain; }
.screenshot-panel[data-paused='true'] .screenshot-image { opacity: .65; }
.expanded-image { display: grid; place-items: center; min-height: 0; background: var(--log-bg); color: var(--log-text); }
.expanded-image img { width: 100%; height: 100%; min-height: 0; object-fit: contain; }
.capture-details { color: var(--muted); font-size: 12px; }
</style>
