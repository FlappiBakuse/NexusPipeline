<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { abortable } from '../control/control-reads';
import type { LiveScreenshot, ScreenshotState } from '../control/live-screenshot';
import { locale, registerMessages, t } from '../app/locale';

const props = defineProps<{ visible: boolean; read: (signal: AbortSignal) => Promise<LiveScreenshot> }>();
const root = ref<HTMLElement>();
const inView = ref(false);
const foreground = ref(!document.hidden);
const paused = ref(false);
const busy = ref(false);
const frame = ref<{ url: string; capturedAt: string; source: 'pc_game' | 'emulator' | null }>();
const state = ref<ScreenshotState>('waiting_run');
const active = computed(() => props.visible && inView.value && foreground.value && !paused.value);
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

registerMessages({
  实时画面: 'Live screenshot',
  立即刷新: 'Refresh now',
  暂停预览: 'Pause preview',
  继续预览: 'Resume preview',
  已暂停: 'Paused',
  '实时画面已暂停，继续预览后立即刷新。': 'Preview is paused. Resume to refresh immediately.',
  等待任务画面: 'Waiting for the running task',
  '正在等待游戏窗口…': 'Waiting for the game window…',
  '正在等待模拟器画面…': 'Waiting for the emulator display…',
  暂时无法获取游戏窗口画面: 'The live screenshot is temporarily unavailable',
  当前游戏画面: 'Current game screenshot',
  '每 5 秒更新': 'Updates every 5 seconds',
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

function stop(): void {
  clearTimeout(timer);
  request?.abort();
  clearFrame();
  state.value = 'waiting_run';
}

function visibilityChanged(): void { foreground.value = !document.hidden; }
watch(active, value => { if (value) void poll(); else stop(); }, { flush: 'sync' });
onMounted(() => {
  observer = new IntersectionObserver(entries => { inView.value = entries.some(entry => entry.isIntersecting); });
  observer.observe(root.value!);
  document.addEventListener('visibilitychange', visibilityChanged);
});
onBeforeUnmount(() => {
  disposed = true;
  observer.disconnect();
  document.removeEventListener('visibilitychange', visibilityChanged);
  stop();
});
</script>

<template>
  <section ref="root" class="screenshot-panel" :aria-label="t('实时画面')">
    <header class="screenshot-heading">
      <strong>{{ t('实时画面') }}</strong>
      <nexus-badge :tone="frame ? 'success' : 'neutral'" :label="t(paused ? '已暂停' : source)" />
      <div class="screenshot-actions">
        <nexus-icon-button icon="refresh" :label="t('立即刷新')" :disabled.prop="busy || !active" @click="poll" />
        <nexus-icon-button :icon="paused ? 'dispatch' : 'pause'" :label="t(paused ? '继续预览' : '暂停预览')"
          @click="paused = !paused" />
      </div>
    </header>
    <div class="screenshot-stage">
      <img v-if="frame" class="screenshot-image" :src="frame.url" :alt="t('当前游戏画面')" />
      <p v-else role="status">{{ t(paused ? '实时画面已暂停，继续预览后立即刷新。' : messages[state]) }}</p>
    </div>
    <footer class="screenshot-footer">
      <span>{{ captureTime ? t('最近更新') + ' ' + captureTime : '' }}</span>
      <span>{{ t(paused ? '已暂停' : '每 5 秒更新') }}</span>
    </footer>
  </section>
</template>

<style scoped>
.screenshot-panel {
  display: flex;
  flex-direction: column;
  gap: 8px;
  height: 100%;
  min-width: 0;
  min-height: 0;
  padding: 10px;
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-md);
  background: var(--content-card-soft);
}
.screenshot-heading, .screenshot-footer, .screenshot-actions { display: flex; align-items: center; gap: 6px; }
.screenshot-heading { flex-wrap: wrap; font-size: 13px; }
.screenshot-actions { margin-inline-start: auto; }
.screenshot-actions nexus-icon-button { --size: 28px; }
.screenshot-stage {
  position: relative;
  display: grid;
  place-items: center;
  flex: 1;
  min-height: 0;
  overflow: hidden;
  border-radius: var(--nx-radius-sm);
  background: var(--log-bg);
  color: var(--log-text);
}
.screenshot-stage p { margin: 0; padding: 8px; text-align: center; font-size: 12px; }
.screenshot-image { position: absolute; inset: 0; width: 100%; height: 100%; object-fit: contain; }
.screenshot-footer { justify-content: space-between; color: var(--muted); font-size: 11px; }
@container run-detail (max-width: 520px) {
  .screenshot-panel { height: auto; }
  .screenshot-stage { flex: none; aspect-ratio: 16 / 9; min-height: 180px; }
}
</style>
