<script setup lang="ts">
import type { DebugProfile } from '../control/debug';
import type { DebugPerformanceState } from './debug-session';
import { debugProfileNames } from './debug-messages';
import { locale, t } from './locale';

defineProps<{ metrics: DebugPerformanceState; profile: DebugProfile }>();
const number = (value: number | null) => value === null ? '—' : new Intl.NumberFormat(locale.value).format(value);
</script>

<template>
  <aside class="debug-perf" :aria-label="t('前端性能调试')">
    <nexus-icon aria-hidden="true" name="dispatch" />
    <dl>
      <div><dt>{{ t('最近路由') }}</dt><dd>{{ number(metrics.route) }}<span v-if="metrics.route !== null"> ms</span></dd></div>
      <div><dt>{{ t('最近控制面请求') }}</dt><dd>{{ number(metrics.request) }}<span v-if="metrics.request !== null"> ms</span></dd></div>
      <div><dt>{{ t('当前档位') }}</dt><dd>{{ t(debugProfileNames[profile]) }}</dd></div>
      <div><dt>{{ t('DOM 节点') }}</dt><dd>{{ number(metrics.nodes) }}</dd></div>
    </dl>
  </aside>
</template>

<style scoped>
.debug-perf {
  position: fixed;
  inset: auto auto 16px calc(222px + 20px);
  z-index: 12;
  display: flex;
  align-items: center;
  gap: 10px;
  max-width: calc(100vw - 630px);
  padding: 7px 11px;
  pointer-events: none;
  color: var(--text);
  background: var(--panel);
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-md);
  box-shadow: var(--nx-surface-shadow);
  font-size: 11px;
}
.debug-perf nexus-icon { flex: none; width: 16px; height: 16px; color: var(--accent); }
.debug-perf dl, .debug-perf dl div { display: flex; align-items: baseline; flex-wrap: wrap; margin: 0; gap: 4px 12px; }
.debug-perf dl div { gap: 4px; }
.debug-perf dt { color: var(--muted); }
.debug-perf dd { margin: 0; font-variant-numeric: tabular-nums; }
@media (max-width: 960px) {
  .debug-perf { inset: 68px 12px auto auto; max-width: calc(100vw - 24px); }
}
</style>
