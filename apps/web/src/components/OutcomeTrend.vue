<script setup lang="ts">
import { computed, ref, useId } from 'vue';
import { registerMessages, t } from '../app/locale';
import type { OutcomeTrendState } from '../control/records';

registerMessages({
  '近 15 天结果': 'Last 15 days',
  '近 15 天暂无执行记录': 'No runs in the last 15 days',
  '近 15 天暂无推送记录': 'No deliveries in the last 15 days',
  '统计加载中…': 'Loading statistics…',
  统计不可用: 'Statistics unavailable',
  今日: 'Today',
  '成功 {n}': 'Success {n}',
  '失败 {n}': 'Failure {n}'
});
const props = defineProps<{ series: OutcomeTrendState; kind?: 'scripts' | 'notifications' }>();
const gradientId = useId();
const keyboardDay = ref<number>();
const pointerDay = ref<number>();
const width = 420, inset = 4, baseline = 34;
const plot = computed(() => {
  const series = props.series;
  if (typeof series === 'string') return;
  const success = series.succeeded.reduce((total, n) => total + n, 0);
  const failure = series.failed.reduce((total, n) => total + n, 0);
  const maximum = Math.max(1, ...series.succeeded, ...series.failed);
  const step = (width - inset * 2) / (series.dates.length - 1);
  const y = (count: number) => baseline - 26 * count / maximum;
  const days = series.dates.map((date, index) => ({ date, x: inset + index * step,
    success: series.succeeded[index]!, failure: series.failed[index]!,
    sy: y(series.succeeded[index]!), fy: y(series.failed[index]!) }));
  const nonzero = days.filter(day => day.success || day.failure);
  return { days, step, success, failure, sparse: nonzero.length <= 3 ? nonzero : [],
    successes: days.map(day => `${day.x},${day.sy}`).join(' '),
    failures: days.map(day => `${day.x},${day.fy}`).join(' ') };
});
const point = computed(() => plot.value?.days[pointerDay.value ?? keyboardDay.value ?? -1]);
const heading = computed(() => point.value?.date ?? t('近 15 天结果'));
const successLabel = computed(() => t('成功 {n}').replace('{n}', String(point.value?.success ?? plot.value?.success ?? 0)));
const failureLabel = computed(() => t('失败 {n}').replace('{n}', String(point.value?.failure ?? plot.value?.failure ?? 0)));
const lastDay = () => (plot.value?.days.length ?? 1) - 1;
const clamp = (day: number) => Math.max(0, Math.min(lastDay(), day));

function inspect(event: KeyboardEvent): void {
  if (!plot.value || !['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return;
  event.preventDefault();
  const day = point.value ? plot.value.days.indexOf(point.value) : lastDay();
  pointerDay.value = undefined;
  keyboardDay.value = event.key === 'Home' ? 0 : event.key === 'End' ? lastDay() :
    clamp(day + (event.key === 'ArrowLeft' ? -1 : 1));
}
function hover(event: PointerEvent): void {
  if (!plot.value) return;
  const { left, width: pixels } = (event.currentTarget as SVGElement).getBoundingClientRect();
  const x = (event.clientX - left) * width / pixels;
  pointerDay.value = clamp(Math.round((x - inset) / plot.value.step));
}
</script>

<template>
  <div class="outcome-trend">
    <template v-if="plot">
      <div class="trend-head" aria-hidden="true">
        <span class="trend-label">{{ heading }}</span>
        <span class="trend-legend">
          <span class="trend-success">● {{ successLabel }}</span>
          <span class="trend-failure">● {{ failureLabel }}</span>
        </span>
      </div>
      <div class="trend-wrap">
        <svg viewBox="0 0 420 42" preserveAspectRatio="none" tabindex="0" role="img"
          :aria-label="`${heading} · ${successLabel} · ${failureLabel}`"
          @focus="keyboardDay ??= lastDay()" @blur="keyboardDay = undefined" @keydown="inspect"
          @pointermove="hover" @pointerleave="pointerDay = undefined">
          <defs>
            <linearGradient :id="gradientId" x2="0" y2="1">
              <stop offset="0" stop-color="var(--ok)" stop-opacity=".24" />
              <stop offset="1" stop-color="var(--ok)" stop-opacity=".02" />
            </linearGradient>
          </defs>
          <path class="trend-guide" d="M0 8H420" stroke-dasharray="4 3" aria-hidden="true" />
          <path class="trend-guide" d="M0 34H420" stroke-dasharray="4 3" aria-hidden="true" />
          <template v-if="plot.success || plot.failure">
            <polygon v-if="plot.success" :points="`4,34 ${plot.successes} 416,34`" :fill="`url(#${gradientId})`" />
            <polyline v-if="plot.success" class="trend-success-line" :points="plot.successes" />
            <polyline v-if="plot.failure" class="trend-failure-line" :points="plot.failures" stroke-dasharray="4 3" />
            <g v-for="day in plot.sparse" :key="day.date">
              <circle v-if="day.success" class="trend-success-dot" :cx="day.x" :cy="day.sy" r="3" />
              <circle v-if="day.failure" class="trend-failure-dot" :cx="day.x" :cy="day.fy" r="3" />
            </g>
          </template>
          <g v-if="point" class="trend-active">
            <path class="trend-cursor" :d="`M${point.x} 2V38`" stroke-dasharray="3 3" />
            <circle v-if="plot.success" class="trend-success-dot" :cx="point.x" :cy="point.sy" r="3.5" />
            <circle v-if="plot.failure && (point.failure || !plot.success)" class="trend-failure-dot" :cx="point.x" :cy="point.fy" r="3.5" />
          </g>
        </svg>
        <div v-if="!plot.success && !plot.failure" class="trend-empty-pill">
          <span>{{ t(kind === 'notifications' ? '近 15 天暂无推送记录' : '近 15 天暂无执行记录') }}</span>
        </div>
      </div>
      <div class="trend-axis" aria-hidden="true">
        <span>{{ plot.days[0]?.date.slice(5) }}</span>
        <span>{{ plot.days[Math.floor(plot.days.length / 2)]?.date.slice(5) }}</span>
        <span>{{ t('今日') }}</span>
      </div>
    </template>
    <span v-else class="trend-label" :aria-busy="series === 'loading'">
      {{ t(series === 'loading' ? '统计加载中…' : '统计不可用') }}
    </span>
  </div>
</template>

<style scoped>
.outcome-trend {
  display: grid;
  grid-template-rows: 16px 34px 14px;
  align-content: center;
  gap: 2px;
  min-width: 0;
  padding: 3px 10px;
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-md);
  background: var(--content-control);
}
.trend-head { display: flex; align-items: center; justify-content: space-between; gap: 8px; font-size: 12px; line-height: 16px; white-space: nowrap; }
.outcome-trend > .trend-label { grid-row: 1 / -1; align-self: center; }
.trend-head > .trend-label { min-width: 0; overflow: hidden; text-overflow: ellipsis; }
.trend-label, .trend-axis { color: var(--muted); font-size: 12px; line-height: 16px; }
.trend-legend { display: flex; gap: 10px; font-weight: 600; font-variant-numeric: tabular-nums; }
.trend-success { color: var(--ok); }
.trend-failure { color: var(--trend-failure); }
.trend-wrap { position: relative; }
.trend-wrap svg { display: block; width: 100%; height: 34px; overflow: visible; }
.trend-wrap polyline { fill: none; stroke-linejoin: round; stroke-linecap: round; }
.trend-guide { stroke: var(--border); }
.trend-success-line { stroke: var(--ok); stroke-width: 2; }
.trend-failure-line { stroke: var(--trend-failure); stroke-width: 1.6; }
.trend-success-dot { fill: var(--ok); }
.trend-failure-dot { fill: var(--trend-failure); }
.trend-active circle { stroke: var(--panel); stroke-width: 1; }
.trend-cursor { stroke: var(--muted); stroke-width: .8; }
.trend-empty-pill { position: absolute; inset: 0; display: grid; place-items: center; pointer-events: none; }
.trend-empty-pill span { padding-inline: 6px; background: var(--content-control); color: var(--muted); font-size: 12px; line-height: 16px; }
.trend-axis { display: flex; justify-content: space-between; font-size: 11px; line-height: 14px; font-variant-numeric: tabular-nums; }
</style>
