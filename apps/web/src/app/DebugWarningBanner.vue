<script setup lang="ts">
import { t } from './locale';
import { diagnosticWarningCopy, type DiagnosticWarning } from './debug-preview';

const { kind, preview } = defineProps<{ kind: DiagnosticWarning; preview: boolean }>();
const emit = defineEmits<{ collapse: []; diagnostics: [] }>();
const copy = diagnosticWarningCopy[kind];
</script>

<template>
  <div class="debug-warning" :data-warning="kind" :data-preview="preview">
    <div class="debug-warning-head">
      <strong>
        <nexus-badge v-if="preview" :tone="kind === 'configuration' ? 'danger' : 'warning'" :label="t('预览')" />
        {{ t(copy.warning) }}
      </strong>
      <button class="debug-warning-collapse" type="button" aria-expanded="true" @click="emit('collapse')">{{ t('收起') }}</button>
    </div>
    <p role="status">{{ t(copy.message) }}</p>
    <div class="debug-warning-actions">
      <button v-if="preview && kind === 'configuration'" type="button" disabled>{{ t('打开配置目录') }}</button>
      <slot v-if="!preview" />
      <button type="button" :disabled="preview" @click="emit('diagnostics')">{{ t('查看系统诊断') }}</button>
    </div>
  </div>
</template>

<style scoped>
.debug-warning {
  --warning-color: var(--warning);
  display: grid;
  gap: 8px;
  inline-size: 100%;
  padding: 11px 13px;
  border: 1px solid var(--border);
  border-inline-start: 3px solid var(--warning-color);
  border-radius: var(--nx-radius-md);
  background: var(--panel);
  box-shadow: 0 8px 24px rgb(15 23 42 / 16%);
  font-size: 12px;
  line-height: 18px;
}
.debug-warning[data-warning='configuration'] { --warning-color: var(--nx-color-danger); }
.debug-warning-head { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
.debug-warning-head strong { display: flex; align-items: center; gap: 6px; font-size: 13px; }
.debug-warning-collapse { flex: none; min-height: 26px; padding: 3px 8px; }
.debug-warning p { margin: 0; color: var(--muted); }
.debug-warning-actions { display: flex; flex-wrap: wrap; justify-content: flex-end; gap: 6px; }
</style>
