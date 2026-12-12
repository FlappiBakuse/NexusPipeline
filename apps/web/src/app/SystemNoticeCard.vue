<script setup lang="ts">
import { t } from './locale';

defineProps<{ title: string; restart?: boolean; badge?: string; preview?: boolean; danger?: boolean; collapsible?: boolean }>();
defineEmits<{ collapse: [] }>();
</script>

<template>
  <section class="debug-warning" :class="{ danger }" :data-preview="preview">
    <button v-if="collapsible" class="debug-warning-head debug-warning-collapse" type="button"
      aria-expanded="true" :aria-label="t('收起')" @click="$emit('collapse')">
      <nexus-icon v-if="restart" aria-hidden="true" name="refresh" />
      <strong>
        <nexus-badge v-if="badge" :tone="danger ? 'danger' : 'warning'" :label="badge" />
        <nexus-badge v-if="preview" :tone="danger ? 'danger' : 'warning'" :label="t('预览')" />
        {{ title }}
      </strong>
      <small>{{ t('收起') }}</small>
      <nexus-icon aria-hidden="true" name="chevronDown" />
    </button>
    <strong v-else>{{ title }}</strong>
    <div class="notice-body" role="status"><slot /></div>
    <div class="debug-warning-actions"><slot name="actions" /></div>
  </section>
</template>

<style scoped>
.debug-warning {
  --warning-color: var(--warning);
  display: grid;
  gap: 10px;
  min-width: 0;
  inline-size: 100%;
  padding: 0 var(--nx-dock-bar-padding-inline) 13px;
  border: 1px solid var(--border);
  border-inline-start: 3px solid var(--warning-color);
  border-radius: var(--nx-radius-md);
  background: var(--panel);
  box-shadow: 0 8px 24px rgb(15 23 42 / 16%);
  font-size: 12px;
  line-height: 18px;
}
.debug-warning.danger { --warning-color: var(--nx-color-danger); }
.debug-warning-head {
  display: flex; align-items: center; justify-content: flex-start; gap: 9px; min-height: 44px;
  margin: 0 calc(-1 * var(--nx-dock-bar-padding-inline)) -10px; text-align: left;
  padding: 10px 14px; border: 0; background: transparent; box-shadow: none; color: var(--text);
}
.debug-warning-head small { margin-inline-start: auto; color: var(--muted); font-weight: 500; font-size: 12px; flex: none; }
.debug-warning-head nexus-icon:first-child { color: var(--warning-color); width: 18px; height: 18px; }
.debug-warning-head nexus-icon:last-child { color: var(--muted); transform: rotate(180deg); }
.debug-warning-head strong { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; font-size: 13px; }
.notice-body { margin: 0; color: var(--muted); }
.debug-warning-actions:empty { display: none; }
.debug-warning-actions { display: flex; flex-wrap: wrap; justify-content: flex-end; gap: 6px; }
@media (max-width: 820px) {
  .debug-warning { padding-bottom: 10px; }
}
</style>
