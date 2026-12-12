<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue';
import type { AppStore } from './store';
import { debugFeedback, debugText } from './debug-messages';
import { diagnosticWarningCopy, diagnosticWarnings } from './debug-preview';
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
const { restartError } = restart;
const restartWarning = computed(() => debug.state.pending ? null : restart.warning.value);
const changes = computed(() => {
  const settings = props.store.state.settings;
  const rows: string[][] = [];
  if (restartWarning.value !== 'real' || !settings?.effective) return rows;
  const { effective: current, saved: { values: next } } = settings;
  const before = current.service, after = next.service;
  const on = (value: boolean) => t(value ? '开启' : '关闭');
  if (before.allowRemoteAccess !== after.allowRemoteAccess)
    rows.push([t('远程访问'), on(before.allowRemoteAccess) + ' → ' + on(after.allowRemoteAccess)]);
  if (before.webPort !== after.webPort)
    rows.push([t('Web 端口'), (props.store.state.status?.currentWebPort || before.webPort || t('自动选择')) +
      ' → ' + (after.webPort || t('自动选择'))]);
  if (before.mcpEnabled !== after.mcpEnabled || before.mcpPort !== after.mcpPort || before.mcpWriteEnabled !== after.mcpWriteEnabled)
    rows.push([t('MCP 服务'), before.mcpEnabled !== after.mcpEnabled ? on(before.mcpEnabled) + ' → ' + on(after.mcpEnabled)
      : before.mcpPort !== after.mcpPort ? before.mcpPort + ' → ' + after.mcpPort : t('工具权限已更改')]);
  if (current.desktop.mode !== next.desktop.mode)
    rows.push([t('桌面模式'), t(next.desktop.mode === 'browser' ? '轻量模式' : '桌面客户端')]);
  if (current.updates.pluginSource !== next.updates.pluginSource) rows.push([t('插件来源'), next.updates.pluginSource]);
  return rows;
});
const diagnostics = computed(() => diagnosticWarnings.filter(kind => debug.warnings.value[kind]));
const warnings = computed(() => restartWarning.value ? [...diagnostics.value, 'restart'] : diagnostics.value);
const summary = computed(() => {
  if (!restartWarning.value) return debugText('{count} 项异常提醒（点击展开）', { count: warnings.value.length });
  if (restart.checking.value) return t('重启结果待确认');
  if (restartWarning.value === 'preview') return debugText('{count} 项异常提醒（点击展开）', { count: warnings.value.length });
  const name = changes.value.length === 1 ? changes.value[0]![0] :
    changes.value.length ? debugText('{count} 项更改', { count: changes.value.length }) : t('服务配置已变更');
  const issue = diagnostics.value.length ? debugText('{count} 项异常', { count: diagnostics.value.length }) + ' · ' : '';
  return issue + t('待重启') + ' · ' + name;
});
const collapsed = ref(false);
watch(() => props.store.state.localRestartRevision, revision => {
  if (revision >= 0 && revision === props.store.state.settings?.saved.revision) collapsed.value = false;
});
const dock = ref<HTMLElement>();
watch(warnings, (current, previous) => {
  if (current.some(kind => kind !== 'restart' && !previous.includes(kind)) ||
      restartWarning.value === 'preview' && !previous.includes('restart'))
    collapsed.value = false;
  else if (restartWarning.value === 'real' && !previous.includes('restart') && !diagnostics.value.length)
    collapsed.value = !restart.checking.value &&
      props.store.state.localRestartRevision !== props.store.state.settings?.saved.revision;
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
    const bounds = element.getBoundingClientRect();
    root.setProperty('--nx-toast-reserved-block', `calc(${window.innerHeight - bounds.top}px + var(--nx-dock-gap) - var(--nx-dock-edge))`);
  };
  const observer = new ResizeObserver(reserve);
  observer.observe(element);
  window.addEventListener('resize', reserve);
  reserve();
  cleanup(() => { window.removeEventListener('resize', reserve); observer.disconnect(); root.removeProperty('--nx-toast-reserved-block'); });
}, { flush: 'post' });
</script>

<template>
  <aside v-if="warnings.length || debug.state.pending" ref="dock" class="app-debug-notices"
    :aria-label="t('系统提醒')">
    <div v-if="debug.state.pending" class="debug-reconnecting" role="status">
      <span>{{ t(reconnecting ? '宿主正在安全重启，正在重新连接…' : '先重新检查上一次重启的结果。') }}</span>
      <button v-if="!reconnecting" type="button" @click="debug.retryRestart">{{ t('重新检查连接') }}</button>
    </div>
    <ServiceRestartNotice v-if="!collapsed && restartWarning" :restart="restart" :changes="changes"
      :danger="diagnostics.includes('configuration')" collapsible @collapse="setCollapsed(true)">
      <div v-for="kind in diagnostics" :key="kind" class="diagnostic" :data-warning="kind" :data-preview="debug.warnings.value[kind] === 'preview'">
        <b>{{ t(diagnosticWarningCopy[kind].warning) }}</b>
        <button v-if="kind === 'configuration' && debug.warnings.value[kind] === 'preview'" type="button" disabled>{{ t('打开配置目录') }}</button>
        <OpenStorageResource v-else-if="kind === 'configuration'" :store="store" kind="config">{{ t('打开配置目录') }}</OpenStorageResource>
        <button type="button" :disabled="debug.warnings.value[kind] === 'preview'" @click="emit('diagnostics')">{{ t('查看系统诊断') }}</button>
      </div>
    </ServiceRestartNotice>
    <template v-else-if="!collapsed">
      <DebugWarningBanner v-for="kind in diagnostics" :key="kind" :kind="kind" :preview="debug.warnings.value[kind] === 'preview'"
        @collapse="setCollapsed(true)" @diagnostics="emit('diagnostics')">
        <OpenStorageResource v-if="kind === 'configuration'" :store="store" kind="config">{{ t('打开配置目录') }}</OpenStorageResource>
      </DebugWarningBanner>
    </template>
    <button v-else-if="warnings.length" type="button" class="debug-warning-pill"
      :class="{ danger: warnings.includes('configuration') }" aria-expanded="false" @click="setCollapsed(false)">
      <nexus-icon v-if="restartWarning === 'real'" name="refresh" aria-hidden="true" />
      <span v-else class="debug-warning-dot" aria-hidden="true" />
      {{ summary }} <small v-if="restartWarning === 'real'">{{ t('展开') }}</small><nexus-icon v-if="restartWarning === 'real'" aria-hidden="true" name="chevronDown" class="expand" />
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
  inline-size: min(380px, var(--nx-dock-end-width, calc(100% - 2 * var(--nx-dock-edge))));
  max-height: 70dvh;
  overflow: auto;
  scrollbar-width: none;
  overscroll-behavior: contain;
  pointer-events: none;
}
.app-debug-notices > * { pointer-events: auto; }
.app-debug-notices:has(.debug-warning-pill) { inline-size: fit-content; max-inline-size: calc(100% - 2 * var(--nx-dock-edge)); }

.diagnostic { display: flex; align-items: center; flex-wrap: wrap; gap: 6px; margin-bottom: 8px; }
.diagnostic b { color: var(--warning); margin-right: auto; }
.diagnostic[data-warning=configuration] b { color: var(--nx-color-danger); }
.diagnostic button { color: var(--accent); background: transparent; border: 0; box-shadow: none; padding: 4px; }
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
.debug-warning-pill:has(.expand) { color: var(--text); font-size: 13px; border-color: color-mix(in srgb, var(--warning-color) 35%, var(--border)); }
.debug-warning-pill nexus-icon:first-child { color: var(--warning-color); }
.debug-warning-pill small { color: var(--muted); font-size: 12px; font-weight: 500; }
.expand { color: var(--muted); }
@media (max-width: 820px) {
  :global(.page-shell:has(.workspace-scroll :focus:is(input, textarea)) .app-debug-notices) { max-height: min(25dvh, 150px); }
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
@media (max-width: 820px) {
  .app-debug-notices {
    position: relative;
    inset: auto;
    order: 1;
    flex: none;
    align-self: flex-end;
    inline-size: min(100%, var(--nx-dock-end-width, 404px));
    max-height: 42dvh;
    padding: 10px 12px;
    box-sizing: border-box;
  }
  .app-debug-notices:has(.debug-warning-pill) { max-inline-size: 100%; }
  .app-debug-notices:has(.restart-notice) { border-block-start: 1px solid var(--border); background: var(--bg); }
  .debug-warning-pill { min-height: 44px; font-size: 12px; }
}
</style>
