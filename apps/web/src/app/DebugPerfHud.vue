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
  inset: auto auto var(--nx-dock-edge) var(--nx-dock-start);
  z-index: 12;
  display: flex;
  align-items: center;
  gap: var(--nx-dock-gap);
  max-width: calc(100vw - var(--nx-dock-start) - var(--nx-dock-edge) - var(--nx-dock-gap) - var(--nx-dock-end-width));
  box-sizing: border-box;
  min-height: var(--nx-dock-bar-height);
  padding: var(--nx-dock-bar-padding-block) var(--nx-dock-bar-padding-inline);
  pointer-events: none;
  color: var(--text);
  background: var(--panel);
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-md);
  box-shadow: var(--nx-surface-shadow);
  font-size: 11px;
  line-height: 18px;
}
.debug-perf nexus-icon { flex: none; width: 16px; height: 16px; color: var(--accent); }
.debug-perf dl, .debug-perf dl div { display: flex; align-items: baseline; min-width: 0; margin: 0; gap: 4px 8px; }
.debug-perf dl div { gap: 4px; }
.debug-perf dt, .debug-perf dd { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.debug-perf dt { color: var(--muted); }
.debug-perf dd { margin: 0; flex-shrink: 0; font-variant-numeric: tabular-nums; }
@media (max-width: 600px) {
  .debug-perf { gap: 4px; }
  .debug-perf nexus-icon { width: 12px; height: 12px; }
  .debug-perf dl { gap: 4px; }
  .debug-perf dt { position: absolute; width: 1px; height: 1px; clip-path: inset(50%); }
  .debug-perf dd { flex-shrink: 1; }
  .debug-perf dd span { display: none; }
}
</style>
