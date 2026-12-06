<script setup lang="ts">
import { computed, ref } from 'vue';
import { registerMessages, t } from '../app/locale';
import type { OutcomeTrendState } from '../control/records';

registerMessages({
  '近 15 天结果': 'Last 15 days',
  '统计加载中…': 'Loading statistics…',
  统计不可用: 'Statistics unavailable',
  '{date} · 成功 {success} · 失败 {failure}': '{date} · Success {success} · Failure {failure}'
});
const props = defineProps<{ series: OutcomeTrendState }>();
const active = ref<number>();
const plot = computed(() => {
  const series = props.series;
  if (typeof series === 'string') return;
  const maximum = Math.max(1, ...series.succeeded, ...series.failed);
  return series.dates.map((date, index) => {
    const success = series.succeeded[index]!, failure = series.failed[index]!;
    return { date, success, failure, x: 8 + 16 * index, sy: 34 - 28 * success / maximum, fy: 34 - 28 * failure / maximum };
  });
});
const point = computed(() => plot.value?.[active.value ?? -1]);
const label = (day: NonNullable<typeof point.value>) =>
  t('{date} · 成功 {success} · 失败 {failure}').replace('{date}', day.date)
    .replace('{success}', String(day.success)).replace('{failure}', String(day.failure));
function inspect(event: KeyboardEvent): void {
  if (!plot.value || !['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return;
  event.preventDefault();
  const end = plot.value.length - 1;
  const next = (active.value ?? end) + (event.key === 'ArrowLeft' ? -1 : 1);
  active.value = event.key === 'Home' ? 0 : event.key === 'End' ? end : Math.max(0, Math.min(end, next));
}
function leave(event: PointerEvent): void {
  active.value = event.currentTarget === document.activeElement ? (plot.value?.length ?? 1) - 1 : undefined;
}
</script>

<template>
  <div class="outcome-trend">
    <template v-if="plot">
      <svg viewBox="0 0 240 40" tabindex="0" role="img" :aria-label="point ? label(point) : t('近 15 天结果')"
        @focus="active ??= plot.length - 1" @blur="active = undefined" @keydown="inspect"
        @pointerleave="leave">
        <path v-if="point" class="trend-cursor" :d="'M' + point.x + ' 2V38'" />
        <g class="trend-success">
          <polyline :points="plot.map(day => day.x + ',' + day.sy).join(' ')" />
          <rect v-for="day in plot" :key="day.date" :x="day.x - 2.5" :y="day.sy - 2.5" width="5" height="5" />
        </g>
        <g class="trend-failure">
          <polyline stroke-dasharray="3 3" :points="plot.map(day => day.x + ',' + day.fy).join(' ')" />
          <polygon v-for="day in plot" :key="day.date"
            :points="`${day.x},${day.fy - 3} ${day.x + 3},${day.fy} ${day.x},${day.fy + 3} ${day.x - 3},${day.fy}`" />
        </g>
        <rect v-for="(day, index) in plot" :key="day.date" :x="day.x - 8" y="0" width="16" height="40"
          fill="transparent" @pointerenter="active = index" />
      </svg>
      <span class="trend-label">{{ point ? label(point) : t('近 15 天结果') }}</span>
    </template>
    <span v-else class="trend-label" :aria-busy="series === 'loading'">
      {{ t(series === 'loading' ? '统计加载中…' : '统计不可用') }}
    </span>
  </div>
</template>

<style scoped>
.outcome-trend { display: grid; align-content: center; min-height: 54px; gap: 2px; min-width: 0; }
.outcome-trend svg { display: block; width: min(240px, 100%); height: auto; overflow: visible; }
.outcome-trend polyline { stroke: currentColor; fill: none; stroke-width: 1.5; }
.trend-success { color: var(--ok); fill: currentColor; }
.trend-failure { color: var(--bad); fill: currentColor; stroke: var(--panel); stroke-width: .6; }
.trend-cursor { stroke: var(--muted); stroke-width: .6; }
.trend-label { color: var(--muted); font-size: 11px; }
</style>
