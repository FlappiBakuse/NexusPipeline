<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { locale, t } from '../app/locale';
import { historyDate, historyDuration } from './history-format';
import type { RecordSummary, RecordTotals } from './dashboard-summary';

const props = defineProps<{
  card: 'orbit-rings' | 'heatmap-90d' | 'time-saved' | 'weekly-wave';
  summary?: RecordSummary;
  dates: string[];
  unavailable: boolean;
}>();
const selected = ref(0);
const dateFocus = ref('');
const format = computed(() => new Intl.NumberFormat(locale.value));
const fmt = (value: number) => format.value.format(value);
const values = computed(() => {
  const byDate = new Map(props.summary?.days.map(day => [day.date, day.totals]));
  return props.dates.map(date => ({ date, totals: byDate.get(date) }));
});
const runs = (row?: RecordTotals) => row?.runs ?? 0;
const today = computed(() => values.value.at(-1)?.totals);
const peak = (items: typeof values.value) => Math.max(0, ...items.map(day => runs(day.totals)));
const fraction = (value: number, total: number) => total ? value / total : 0;
const percent = (value: number) => Math.round(value * 100) + '%';
const rings = computed(() => {
  const total = runs(today.value);
  const success = fraction(today.value?.succeeded ?? 0, total);
  const measured = fraction(today.value?.measuredCount ?? 0, total);
  const recentPeak = peak(values.value.slice(-7));
  return [
    { label: '今日运行', value: fmt(total), ratio: fraction(total, recentPeak), detail: t('近七日峰值') + ' ' + fmt(recentPeak) + ' ' + t('次'), tone: 'accent', radius: 76 },
    { label: '成功率', value: total ? percent(success) : '—', ratio: success, detail: t('成功') + ' ' + fmt(today.value?.succeeded ?? 0) + ' / ' + fmt(total), tone: 'ok', radius: 61 },
    { label: '耗时测量率', value: total ? percent(measured) : '—', ratio: measured, detail: t('已测耗时') + ' ' + fmt(today.value?.measuredCount ?? 0) + ' / ' + fmt(total), tone: 'lilac', radius: 46 }
  ];
});
const activeRing = ref<number>();
const ring = computed(() => rings.value[activeRing.value ?? selected.value]!);
const heat = computed(() => {
  const maximum = peak(values.value);
  return values.value.map(({ date, totals }) => {
    const total = runs(totals);
    const level = Math.ceil(fraction(total, maximum) * 4);
    const failed = totals?.failed ?? 0;
    return { date, level, failed, detail: historyDate(date) + ' · ' + fmt(total) + ' ' + t('次') +
      (failed ? ' · ' + t('失败') + ' ' + fmt(failed) : '') };
  });
});
const plot = ref<HTMLElement>();
const weeks = ref(36);
watch(plot, (element, _, cleanup) => {
  if (!element) return;
  const observer = new ResizeObserver(([entry]) => {
    if (!entry) return;
    const { width, height } = entry.contentRect;
    if (!width || !height) return;
    const gap = Math.max(2, Math.min(4, width * 0.007));
    const pitch = Math.min(20, (height + gap) / 7);
    weeks.value = Math.min(36, Math.ceil((width + gap) / pitch));
    dateFocus.value = '';
  });
  observer.observe(element);
  cleanup(() => observer.disconnect());
});
const visibleHeat = computed(() => heat.value.slice(-7 * weeks.value));
const periodRuns = computed(() => values.value.slice(-7 * weeks.value).reduce((sum, row) => sum + runs(row.totals), 0));
const streak = computed(() => {
  let days = 0;
  for (let index = values.value.length - 1; index >= 0; index--) {
    const count = runs(values.value[index]?.totals);
    if (!count && index === values.value.length - 1) continue;
    if (!count) break;
    days++;
  }
  return days;
});
const wave = computed(() => {
  const days = values.value.slice(-28);
  const maximum = peak(days);
  return days.map(({ date, totals }) => ({
    date, height: percent(fraction(runs(totals), maximum)), peak: !!maximum && runs(totals) === maximum,
    detail: historyDate(date) + ' · ' + fmt(runs(totals)) + ' ' + t('次')
  }));
});
const measured = (items: typeof values.value) => items.reduce((sum, day) => sum + (day.totals?.measuredMilliseconds ?? 0), 0);
const spark = computed(() => {
  const sums = Array.from({ length: 36 }, (_, index) => measured(values.value.slice(index * 7, (index + 1) * 7)));
  const maximum = Math.max(...sums);
  return sums.map((sum, index) => (index * 220 / 35) + ',' + (43 - 39 * fraction(sum, maximum))).join(' ');
});
const share = computed(() => {
  const recent = values.value.slice(-28);
  const total = measured(recent);
  return ['accent', 'lilac', 'ok', 'warn'].map((tone, index) => {
    const value = measured(recent.slice(index * 7, (index + 1) * 7));
    return { label: (index === 3 ? t('近一周') : (3 - index) + ' ' + t('周前')), value, ratio: fraction(value, total), tone };
  });
});
const title = computed(() => ({
  'orbit-rings': '今日脉冲', 'heatmap-90d': '运行热力', 'time-saved': '累计自动化时长', 'weekly-wave': '执行波谱'
})[props.card]);
</script>

<template>
  <header class="dashboard-card-head">
    <h2>
      <span class="dashboard-card-icon"><svg viewBox="0 0 24 24" aria-hidden="true">
        <template v-if="card === 'orbit-rings'"><circle cx="12" cy="12" r="9" /><circle cx="12" cy="12" r="4" /></template>
        <path v-else-if="card === 'heatmap-90d'" d="M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h7v7h-7z" />
        <path v-else-if="card === 'weekly-wave'" d="M2 12h4l3-8 4 16 3-8h6" />
        <path v-else d="m13 2-9 12h8l-1 8 9-12h-8z" />
      </svg></span>
      {{ t(title) }}
    </h2>
    <span v-if="summary && card === 'orbit-rings' && today?.measuredCount" class="dashboard-badge ok">{{ historyDuration(today.measuredMilliseconds) }}</span>
    <span v-if="summary && card === 'heatmap-90d'" class="dashboard-streak" :title="t('连续有运行记录的天数')">{{ t('连续') }} <b>{{ fmt(streak) }} {{ t('天') }}</b></span>
    <span v-if="summary && card === 'time-saved'" class="dashboard-badge quiet">{{ t('近') }} 36 {{ t('周') }}</span>
    <span v-if="summary && card === 'weekly-wave'" class="dashboard-badge quiet">{{ t('峰值') }} {{ fmt(peak(values.slice(-28))) }}</span>
  </header>
  <div v-if="!summary" class="dashboard-card-empty">{{ t(unavailable ? '运行数据不可用' : '正在读取运行数据…') }}</div>
  <template v-else-if="card === 'orbit-rings'">
    <div class="dashboard-orbit dashboard-plot">
      <div class="dashboard-ring">
        <svg viewBox="0 0 180 180" aria-hidden="true">
          <g v-for="(metric, index) in rings" :key="metric.label" :data-tone="metric.tone" :data-selected="metric === ring"
            @pointerenter="activeRing = index" @pointerleave="activeRing = undefined">
            <circle class="dashboard-ring-track" cx="90" cy="90" :r="metric.radius" />
            <circle v-if="metric.ratio" class="dashboard-ring-value" cx="90" cy="90" :r="metric.radius" pathLength="100"
              :stroke-dasharray="metric.ratio * 100 + ' 100'" transform="rotate(-90 90 90)" />
          </g>
        </svg>
        <div class="dashboard-ring-readout" aria-hidden="true"><strong>{{ ring.value }}</strong><span>{{ t(ring.label) }}</span></div>
      </div>
      <div class="dashboard-metrics">
        <button v-for="(metric, index) in rings" :key="metric.label" type="button" :data-tone="metric.tone"
          :aria-pressed="selected === index" :title="metric.detail"
          @pointerenter="activeRing = index" @pointerleave="activeRing = undefined"
          @focus="activeRing = index" @blur="activeRing = undefined" @click="selected = index">
          <i class="dashboard-metric-dot"></i><span><strong>{{ metric.value }}</strong><small>{{ t(metric.label) }}</small>
            <i class="dashboard-meter"><b :style="{ inlineSize: percent(metric.ratio) }"></b></i></span>
        </button>
      </div>
    </div>
    <footer class="dashboard-chart-foot">{{ ring.detail }}</footer>
  </template>
  <div v-else-if="card === 'heatmap-90d'" class="dashboard-heat">
    <div ref="plot" class="dashboard-heat-plot dashboard-plot">
      <div class="dashboard-heat-grid" :style="{ '--weeks': weeks }" :aria-label="t('按日运行热力')" @pointerleave="dateFocus = ''">
        <span v-for="day in visibleHeat" :key="day.date" :title="day.detail" :data-level="day.level" :data-failed="day.failed || undefined"
          @pointerenter="dateFocus = day.detail" @click="dateFocus = day.detail"></span>
      </div>
    </div>
    <footer class="dashboard-chart-foot">
      <span v-if="dateFocus">{{ dateFocus }}</span>
      <span v-else>{{ fmt(periodRuns) }} {{ t('次') }}{{ t('运行') }}</span>
      <span class="dashboard-heat-scale" aria-hidden="true"><i v-for="level in 5" :key="level" :data-level="level - 1"></i></span>
    </footer>
  </div>
  <div v-else-if="card === 'weekly-wave'" class="dashboard-wave" @pointerleave="dateFocus = ''">
    <div class="dashboard-wave-plot dashboard-plot">
      <div class="dashboard-wave-bars">
        <div v-for="day in wave" :key="day.date" :title="day.detail" @pointerenter="dateFocus = day.detail">
          <i :class="{ peak: day.peak }" :style="{ blockSize: day.height }"></i><small>{{ day.date.slice(-2) }}</small>
        </div>
      </div>
    </div>
    <footer class="dashboard-chart-foot"><span v-if="dateFocus">{{ dateFocus }}</span>
      <span v-else>{{ t('近') }} <b class="dashboard-wave-period"></b> {{ t('天') }}</span></footer>
  </div>
  <div v-else class="dashboard-telemetry">
    <div class="dashboard-duration-plot dashboard-plot">
      <div class="dashboard-duration-line">
        <strong class="dashboard-duration">{{ historyDuration(summary.totals.measuredMilliseconds) }}</strong>
        <small>{{ t('近一周') }} · {{ historyDuration(share[3]!.value) }}</small>
      </div>
      <svg class="dashboard-spark" viewBox="0 0 220 46" preserveAspectRatio="none" aria-hidden="true">
        <line x1="0" x2="220" y1="44" y2="44" />
        <polygon :points="'0,46 ' + spark + ' 220,46'" />
        <polyline :points="spark" vector-effect="non-scaling-stroke" />
      </svg>
    </div>
    <div class="dashboard-share">
      <div class="dashboard-share-legend">
        <span v-for="period in share" :key="period.tone" :data-tone="period.tone" :title="historyDuration(period.value)">
          <i class="dashboard-metric-dot"></i>{{ period.label }} <b>{{ percent(period.ratio) }}</b>
        </span>
      </div>
    </div>
  </div>
</template>
