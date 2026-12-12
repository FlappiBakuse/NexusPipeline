<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { locale, t } from '../app/locale';
import { historyDate, historyDuration } from './history-format';
import type { DashboardSize } from '../control/interface';
import type { RecordSummary, RecordTotals } from './dashboard-summary';

const props = defineProps<{
  card: 'orbit-rings' | 'heatmap-90d' | 'time-saved' | 'weekly-wave';
  size: DashboardSize;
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
  const recentPeak = weekPeak.value;
  return [
    { label: '今日运行', value: fmt(total), ratio: fraction(total, recentPeak), detail: t('近七日峰值') + ' ' + fmt(recentPeak) + ' ' + t('次'), tone: 'accent', radius: 76 },
    { label: '成功率', value: total ? percent(success) : '—', ratio: success, detail: t('成功') + ' ' + fmt(today.value?.succeeded ?? 0) + ' / ' + fmt(total), tone: 'ok', radius: 61 },
    { label: '耗时测量率', value: total ? percent(measured) : '—', ratio: measured, detail: t('已测耗时') + ' ' + fmt(today.value?.measuredCount ?? 0) + ' / ' + fmt(total), tone: 'lilac', radius: 46 }
  ];
});
const activeRing = ref<number>();
const ring = computed(() => rings.value[activeRing.value ?? selected.value]!);
const compact = computed(() => props.size === 'small');
const dayCount = computed(() => compact.value ? 14 : 28);
const lastWeek = computed(() => values.value.slice(-7));
const weekPeak = computed(() => peak(lastWeek.value));
const count = (items: typeof values.value) => items.reduce((sum, row) => sum + runs(row.totals), 0);
const dayLabel = (date: string) => weekday.value.format(new Date(date + 'T12:00:00'));
const dateLabel = (date: string) => date.slice(5).replace('-', '/');
const weekday = computed(() => new Intl.DateTimeFormat(locale.value, { weekday: 'narrow' }));
const days = computed(() => values.value.slice(-dayCount.value));
const peakDay = computed(() => {
  const maximum = peak(days.value);
  return days.value.find(day => runs(day.totals) === maximum);
});
const empty = computed(() => {
  if (props.card === 'orbit-rings' && !runs(today.value)) return ['今天还没有运行', '首次运行结束后显示今日结果'];
  if (props.card === 'weekly-wave' && !count(days.value)) return ['暂无运行记录', '有记录的日期会出现在这里'];
  if (props.card === 'time-saved' && !props.summary?.totals.measuredCount) return ['暂无耗时记录', '首次测得耗时后开始累计'];
});
const single = computed(() => {
  if (props.card === 'orbit-rings' && runs(today.value) === 1) return values.value.at(-1);
  if (props.card === 'time-saved' && props.summary?.totals.measuredCount === 1)
    return values.value.find(row => row.totals?.measuredCount);
});
const heatDays = computed(() => values.value.slice(-7 * weeks.value));
const high = computed(() => peak(heatDays.value));
const activeDays = computed(() => heatDays.value.filter(row => runs(row.totals)));
const labels = computed(() => {
  const n = Math.min(6, Math.max(2, Math.floor(weeks.value / 5) + 1));
  return Array.from({ length: n }, (_, i) => dateLabel(heatDays.value[Math.round(i * (heatDays.value.length - 1) / (n - 1))]!.date));
});
const visibleHeat = computed(() => {
  const maximum = high.value;
  return heatDays.value.map(({ date, totals }) => {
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
    const pitch = Math.min(32, (height + gap) / 7);
    weeks.value = Math.min(36, Math.ceil((width + gap) / pitch));
    dateFocus.value = '';
  });
  observer.observe(element);
  cleanup(() => observer.disconnect());
});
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
  const maximum = peak(days.value);
  const bars = days.value.map(({ date, totals }) => ({
    date, value: runs(totals), height: percent(fraction(runs(totals), maximum)), peak: !!maximum && runs(totals) === maximum,
    label: compact.value ? date.slice(-2) : dayLabel(date),
    detail: historyDate(date) + ' · ' + fmt(runs(totals)) + ' ' + t('次')
  }));
  return compact.value ? [bars] : Array.from({ length: 4 }, (_, i) => bars.slice(i * 7, i * 7 + 7));
});
const measured = (items: typeof values.value) => items.reduce((sum, day) => sum + (day.totals?.measuredMilliseconds ?? 0), 0);
const weekly = computed(() => Array.from({ length: 36 }, (_, index) => measured(values.value.slice(index * 7, (index + 1) * 7))));
const maximum = computed(() => Math.max(...weekly.value));
const spark = computed(() => weekly.value.map((sum, index) => (index * 220 / 35) + ',' + (43 - 39 * fraction(sum, maximum.value))).join(' '));
const recent = computed(() => measured(values.value.slice(-28)));
const delta = computed(() => weekly.value[35]! - weekly.value[34]!);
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
    <span v-if="summary && card === 'weekly-wave'" class="dashboard-badge quiet">{{ dayCount }} {{ t('天') }} · {{ fmt(count(days)) }} {{ t('次') }}</span>
  </header>
  <div v-if="!summary || unavailable" class="dashboard-card-empty">{{ t(unavailable ? '运行数据不可用' : '正在读取运行数据…') }}</div>
  <div v-else-if="empty" class="dashboard-placeholder">
    <svg viewBox="0 0 120 94" aria-hidden="true">
      <g v-if="card === 'weekly-wave'"><path v-for="i in 9" :key="i" :d="'M' + (i * 12) + ' 74v-' + (i % 3 * 13 + 22)" /></g>
      <g v-else-if="card === 'time-saved'"><circle cx="60" cy="51" r="33"/><path d="M52 8h16M60 8v10M60 30v22l13 6"/></g>
      <g v-else><circle v-for="r in [20,30,40]" :key="r" cx="60" cy="47" :r="r"/></g>
    </svg>
    <div><b>{{ t(empty[0]!) }}</b><small>{{ t(empty[1]!) }}</small></div>
  </div>
  <div v-else-if="single?.totals" class="dashboard-placeholder">
    <div v-if="card === 'orbit-rings'" class="single-run" :class="{ success: single.totals.succeeded }">
      <strong>1 {{ t('次') }}</strong><small>{{ t('今日运行') }}</small>
    </div>
    <div v-else class="single-time">
      <svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="10"/><path d="M12 5v7l5 3"/></svg>
      <strong>{{ historyDuration(single.totals.measuredMilliseconds) }}</strong>
    </div>
    <div class="single-record"><b>{{ historyDate(single.date) }}</b>
      <small v-if="card === 'orbit-rings'">{{ single.totals.succeeded ? t('成功') : single.totals.failed ? t('失败') : t('其他') }} ·
        {{ single.totals.measuredCount ? historyDuration(single.totals.measuredMilliseconds) : t('耗时未知') }}</small>
      <small v-else>{{ t('已测') }} 1 / {{ fmt(summary.totals.runs) }}</small>
    </div>
  </div>
  <template v-else-if="card === 'orbit-rings'">
    <div v-if="!compact" class="dashboard-dials">
      <button v-for="(metric, index) in rings" :key="metric.label" type="button" :data-tone="metric.tone"
        :aria-pressed="selected === index" @click="selected = index">
        <span class="dial"><svg viewBox="0 0 100 100" aria-hidden="true">
          <circle cx="50" cy="50" r="44" class="dashboard-ring-track"/>
          <circle v-if="metric.ratio" class="dashboard-ring-value" cx="50" cy="50" r="44" pathLength="100"
            :stroke-dasharray="metric.ratio * 100 + ' 100'" transform="rotate(-90 50 50)"/>
        </svg><strong>{{ metric.value }}</strong></span>
        <span>{{ t(metric.label) }}<small>{{ metric.detail }}</small></span>
      </button>
    </div>
    <div v-else class="dashboard-orbit dashboard-plot">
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
    <footer v-if="size !== 'large'" class="dashboard-chart-foot">
      <span>{{ ring.detail }}</span>
      <b v-if="!compact">{{ t('七日共') }} {{ fmt(count(lastWeek)) }} {{ t('次') }}</b>
    </footer>
    <footer v-else class="dashboard-chart-foot">
      <div class="week-summary">{{ t('近七日运行') }}<strong>{{ fmt(count(lastWeek)) }} {{ t('次') }}</strong>
        {{ t('日均') }} {{ (count(lastWeek) / 7).toFixed(1) }} {{ t('次') }}</div>
      <div class="dashboard-recent">
        <span v-for="day in lastWeek" :key="day.date" :title="historyDate(day.date)">
          <i :class="{ peak: runs(day.totals) === weekPeak }" :style="{ height: percent(fraction(runs(day.totals), weekPeak)) }">
            <small>{{ fmt(runs(day.totals)) }}</small>
          </i><small>{{ dayLabel(day.date) }}</small>
        </span>
      </div>
    </footer>
  </template>
  <template v-else-if="card === 'heatmap-90d'">
    <div class="dashboard-heat">
      <div class="calendar">
        <div v-if="!compact" class="months"><small v-for="date in labels" :key="date">{{ date }}</small></div>
        <div ref="plot" class="dashboard-heat-plot dashboard-plot">
          <div class="dashboard-heat-grid" :style="{ '--weeks': weeks }" :aria-label="t('按日运行热力')" @pointerleave="dateFocus = ''">
            <span v-for="day in visibleHeat" :key="day.date" :title="day.detail" :data-level="day.level" :data-failed="day.failed || undefined"
              @pointerenter="dateFocus = day.detail" @click="dateFocus = day.detail"></span>
          </div>
        </div>
      </div>
      <div v-if="!compact" class="dashboard-kpis">
        <span>{{ t('活跃天数') }}<b>{{ activeDays.length }} {{ t('天') }}</b></span>
        <span>{{ t('单日峰值') }}<b>{{ fmt(high) }} {{ t('次') }}</b></span>
        <span v-if="size === 'large'">{{ t('有失败的日期') }}<b>{{ activeDays.filter(row => row.totals?.failed).length }} {{ t('天') }}</b></span>
      </div>
    </div>
    <footer class="dashboard-chart-foot dashboard-heat">
      <span v-if="dateFocus">{{ dateFocus }}</span>
      <span v-else>{{ t('近') }} {{ weeks }} {{ t('周') }} · {{ count(heatDays) === 1 ? historyDate(activeDays[0]!.date) + ' · ' : '' }}{{ fmt(count(heatDays)) }} {{ t('次') }}</span>
      <span v-if="activeDays.length > 1" class="dashboard-heat-scale" aria-hidden="true"><i v-for="level in 5" :key="level" :data-level="level - 1"></i></span>
    </footer>
  </template>
  <template v-else-if="card === 'weekly-wave'">
    <div class="dashboard-wave" @pointerleave="dateFocus = ''">
      <div v-for="week in wave" :key="week[0]!.date">
        <div v-if="!compact" class="months"><small>{{ dateLabel(week[0]!.date) }} – {{ dateLabel(week.at(-1)!.date) }}</small>
          <b>{{ fmt(week.reduce((sum, day) => sum + day.value, 0)) }} {{ t('次') }}</b></div>
        <div class="bars">
          <div v-for="day in week" :key="day.date" :title="day.detail" @pointerenter="dateFocus = day.detail" @click="dateFocus = day.detail">
            <i :class="{ peak: day.peak }" :style="{ height: day.height }"><small v-if="size === 'large' && day.value">{{ fmt(day.value) }}</small></i>
            <small>{{ day.label }}</small>
          </div>
        </div>
      </div>
    </div>
    <footer class="dashboard-chart-foot"><span>{{ dateFocus || t('日均') + ' ' + (count(days) / dayCount).toFixed(1) }}</span>
      <b v-if="peakDay">{{ dateLabel(peakDay.date) }} · {{ t('峰值') }} {{ fmt(runs(peakDay.totals)) }} {{ t('次') }}</b></footer>
  </template>
  <template v-else>
    <div class="dashboard-telemetry">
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
        <div v-if="!compact" class="months"><small>36 {{ t('周前') }}</small><small>18 {{ t('周前') }}</small><small>{{ t('近一周') }}</small></div>
      </div>
      <div class="dashboard-share">
        <b v-if="!compact">{{ t('最近四周') }} · {{ historyDuration(recent) }}</b>
        <div class="dashboard-share-legend">
          <span v-for="period in share" :key="period.tone" :data-tone="period.tone" :title="historyDuration(period.value)">
            <i v-if="compact" class="dashboard-metric-dot"></i>{{ period.label }}
            <template v-if="!compact"><i class="dashboard-meter"><b :style="{ width: percent(period.ratio) }"></b></i>{{ historyDuration(period.value) }}</template>
            <b>{{ recent ? percent(period.ratio) : '—' }}</b>
          </span>
        </div>
      </div>
    </div>
    <footer v-if="size === 'large'" class="dashboard-kpis">
      <span>{{ t('周均耗时') }}<b>{{ historyDuration(Math.round(summary.totals.measuredMilliseconds / 36)) }}</b></span>
      <span>{{ t('单周最长') }}<b>{{ historyDuration(maximum) }}</b></span>
      <span>{{ t('最近四周') }}<b>{{ historyDuration(recent) }}</b></span>
      <span>{{ t('较上周') }}<b>{{ delta > 0 ? '+' : delta < 0 ? '−' : '' }}{{ historyDuration(Math.abs(delta)) }}</b></span>
    </footer>
  </template>
</template>
