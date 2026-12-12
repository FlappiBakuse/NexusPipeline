<script setup lang="ts">
import { ref } from 'vue';
import { registerMessages, t } from '../app/locale';
import { scriptLogRoleLabels, type ScriptLogRole, type ScriptLogSelection } from '../control/live-log-tail';

defineProps<{ title: string; roles: readonly ScriptLogRole[]; selected: ScriptLogSelection; hideTitle?: boolean; live?: boolean }>();
const emit = defineEmits<{ select: [role: ScriptLogSelection]; scroll: [] }>();
const viewport = ref<HTMLElement>();
defineExpose({ viewport });

registerMessages({ 实时日志: 'Live log', 前置: 'Pre-hook', 主任务: 'Main task', 后置: 'Post-hook' });
</script>

<template>
  <div class="script-log-panel" :class="{ 'script-log-live': live }">
    <header class="script-log-toolbar">
      <strong v-if="!hideTitle">{{ title }}</strong>
      <div class="script-log-tools">
        <div v-if="roles.length" class="script-log-roles" role="group" :aria-label="t('日志来源')">
          <button v-for="role in (['all', ...roles] as const)" :key="role" type="button"
            :data-role="role" :aria-pressed="selected === role" @click="emit('select', role)">
            {{ t(scriptLogRoleLabels[role]) }}
          </button>
        </div>
        <slot name="tools" />
      </div>
    </header>
    <slot name="search" />
    <nexus-scroll-area ref="viewport" class="script-log-body" :class="live ? 'run-log' : 'history-log-preview'"
      direction="vertical" :label="title" @scroll="emit('scroll')">
      <slot />
    </nexus-scroll-area>
    <footer v-if="$slots.footer" class="script-log-footer"><slot name="footer" /></footer>
  </div>
</template>

<style scoped>
.script-log-panel {
  display: flex;
  flex-direction: column;
  min-width: 0;
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-md);
  overflow: clip;
  background: var(--log-bg);
  color: var(--log-text);
  box-shadow: var(--nx-surface-shadow);
}
.script-log-live { height: 100%; min-height: 0; }
.script-log-toolbar {
  display: flex;
  flex-wrap: wrap;
  justify-content: space-between;
  align-items: center;
  gap: 4px 8px;
  padding: 5px 12px;
  border-bottom: 1px solid var(--border);
  font-size: 12px;
}
.script-log-tools { margin-inline-start: auto; }
.script-log-live { box-shadow: none; }
.script-log-live .script-log-body:has(.log-empty) { --_nexus-scroll-content-height: 100%; }
.script-log-live .script-log-toolbar strong { color: var(--text); font-size: 13px; }
.script-log-live .script-log-footer :slotted(small) { font-size: 11px; }
.script-log-live .script-log-footer { display: flex; align-items: center; justify-content: space-between; min-height: 34px; color: var(--muted); font-size: 12px; }
.script-log-live .script-log-toolbar { min-height: 41px; }
@media (max-width: 480px) {
  .script-log-live .script-log-toolbar { padding: 0 12px; gap: 4px; }
  .script-log-live .script-log-tools, .script-log-live .script-log-roles { gap: 1px; }
  .script-log-live .script-log-roles button { font-size: 11px; padding: 0 3px; }
}
.script-log-toolbar strong { color: var(--muted); }
.script-log-roles, .script-log-tools {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
  align-items: center;
}
.script-log-footer { border-top: 1px solid var(--border); padding: 0 12px; }
.script-log-roles button {
  min-height: var(--nx-action-height, 26px);
  padding: 1px 6px;
  border-color: transparent;
  border-radius: var(--nx-radius-sm);
  background: transparent;
  color: var(--muted);
  font-size: 12px;
  box-shadow: none;
}
.script-log-roles button[aria-pressed='true'] {
  border-color: var(--border);
  background: var(--accent-soft);
  color: var(--text);
}
.script-log-body {
  min-width: 0;
  min-height: 0;
  flex: 1;
}
.history-log-preview {
  min-height: 84px;
  max-height: 260px;
  background: inherit;
}
.script-log-body :slotted(pre) {
  margin: 0;
  padding: 12px;
  color: var(--log-text);
  font: 12px/1.6 'Cascadia Mono', Consolas, monospace;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}
</style>
