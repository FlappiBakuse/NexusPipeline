<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue';
import type { AppStore } from './store';
import { debugFeedback, debugText } from './debug-messages';
import { diagnosticWarnings } from './debug-preview';
import DebugWarningBanner from './DebugWarningBanner.vue';
import ServiceRestartNotice from './ServiceRestartNotice.vue';
import OpenStorageResource from '../components/OpenStorageResource.vue';
import { t } from './locale';

const props = defineProps<{ store: AppStore }>();
const emit = defineEmits<{ diagnostics: [] }>();
const debug = props.store.debug;
const toast = computed(() => debug.visible.value ? debug.preview.state.toast : null);
const reconnecting = computed(() => debug.state.action === 'submitting' || debug.state.action === 'reconnecting');
const restart = props.store.restart;
const { warning: restartWarning, restartError } = restart;
const diagnostics = computed(() => diagnosticWarnings.filter(kind => debug.warnings.value[kind]));
const warnings = computed(() => restartWarning.value ? [...diagnostics.value, 'restart'] : diagnostics.value);
const collapsed = ref(false);
const dock = ref<HTMLElement>();
watch(warnings, (current, previous) => {
  if (current.some(kind => !previous.includes(kind))) collapsed.value = false;
});

async function setCollapsed(value: boolean) {
  collapsed.value = value;
  await nextTick();
  dock.value?.querySelector<HTMLButtonElement>(value ? '.debug-warning-pill' : '.debug-warning-collapse')?.focus();
}

watch(dock, (element, _, cleanup) => {
  if (!element) return;
  const root = document.documentElement.style;
  const reserve = () => {
    root.setProperty('--nx-toast-reserved-block', `calc(${element.getBoundingClientRect().height}px + var(--nx-dock-gap))`);
  };
  const observer = new ResizeObserver(reserve);
  observer.observe(element);
  reserve();
  cleanup(() => { observer.disconnect(); root.removeProperty('--nx-toast-reserved-block'); });
}, { flush: 'post' });
</script>

<template>
  <aside v-if="warnings.length || debug.state.pending" ref="dock" class="app-debug-notices" :aria-label="t('系统提醒')">
    <div v-if="debug.state.pending" class="debug-reconnecting" role="status">
      <span>{{ t(reconnecting ? '宿主正在安全重启，正在重新连接…' : '先重新检查上一次重启的结果。') }}</span>
      <button v-if="!reconnecting" type="button" @click="debug.retryRestart">{{ t('重新检查连接') }}</button>
    </div>
    <template v-if="!collapsed">
      <DebugWarningBanner v-for="kind in diagnostics" :key="kind" :kind="kind" :preview="debug.warnings.value[kind] === 'preview'"
        @collapse="setCollapsed(true)" @diagnostics="emit('diagnostics')">
        <OpenStorageResource v-if="kind === 'configuration'" :store="store" kind="config">{{ t('打开配置目录') }}</OpenStorageResource>
      </DebugWarningBanner>
      <ServiceRestartNotice v-if="restartWarning" :restart="restart" collapsible @collapse="setCollapsed(true)" />
    </template>
    <button v-else-if="warnings.length" type="button" class="debug-warning-pill"
      :class="{ danger: warnings.includes('configuration') }" aria-expanded="false" @click="setCollapsed(false)">
      <span class="debug-warning-dot" aria-hidden="true" />
      {{ debugText('{count} 项异常提醒（点击展开）', { count: warnings.length }) }}
    </button>
  </aside>
  <nexus-toast v-if="restartError" tone="danger" :message.prop="t(restartError)" @nexus-close="restart.dismissError" />
  <nexus-toast v-if="debug.visible.value && debug.state.feedback" :tone="debug.state.feedback.tone"
    :message.prop="debugFeedback(debug.state.feedback.message)" @nexus-close="debug.dismissFeedback" />
  <nexus-toast v-if="toast" :key="toast.id" class="debug-preview-toast" :tone="toast.tone"
    :message.prop="t(toast.message)" @nexus-close="debug.preview.dismissToast" />
</template>

<style scoped>
.app-debug-notices {
  position: fixed;
  inset: auto var(--nx-dock-edge) var(--nx-dock-edge) auto;
  z-index: 13;
  display: grid;
  justify-items: end;
  align-content: start;
  gap: var(--nx-dock-gap);
  inline-size: min(350px, var(--nx-dock-end-width, calc(100% - 2 * var(--nx-dock-edge))));
  overflow: visible;
  pointer-events: none;
}
.app-debug-notices > * { pointer-events: auto; }
.debug-warning-pill {
  --warning-color: var(--warning);
  display: inline-flex;
  align-items: center;
  gap: 6px;
  box-sizing: border-box;
  max-width: 100%;
  min-height: var(--nx-dock-bar-height);
  padding: var(--nx-dock-bar-padding-block) var(--nx-dock-bar-padding-inline);
  border: 1px solid var(--warning-color);
  border-radius: 999px;
  background: var(--panel);
  color: var(--warning-color);
  font-size: 11px;
  font-weight: 700;
  line-height: 18px;
  box-shadow: 0 4px 12px rgb(15 23 42 / 14%);
}
.debug-warning-pill.danger { --warning-color: var(--nx-color-danger); }
.debug-warning-pill:hover { background: var(--content-control); }
.debug-warning-dot { flex: none; width: 7px; height: 7px; border-radius: 50%; background: currentColor; }
.debug-reconnecting {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
  justify-content: space-between;
  padding: 8px 12px;
  border: 1px solid var(--warning);
  border-radius: var(--nx-radius-md);
  background: var(--panel);
  color: var(--muted);
  font-size: 12px;
}
</style>
