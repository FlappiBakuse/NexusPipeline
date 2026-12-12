<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { registerMessages, t } from '../app/locale';
import RunMonitorDialog from '../components/RunMonitorDialog.vue';
import type { RunMonitorStep } from './execution-text';

const props = defineProps<{
  title: string; currentName?: string; label: string; steps: readonly RunMonitorStep[]; visible: boolean; summaryLimit: 2 | 3 | 5;
}>();
const expanded = ref(false);
const page = ref(0);
const pageSize = 6;
const active = computed(() => props.steps.findIndex(step => step.appearance === 'current'));
const cursor = computed(() => {
  if (active.value >= 0) return active.value;
  const next = props.steps.findIndex(step => step.appearance === 'pending');
  return next >= 0 ? next : props.steps.length - 1;
});
const count = computed(() => Math.ceil(props.steps.length / pageSize));
const first = computed(() => page.value * pageSize);
const currentPage = computed(() => props.steps.slice(first.value, first.value + pageSize));
const before = computed(() => Math.min(
  Math.max(0, cursor.value - Math.floor((props.summaryLimit - 1) / 2)),
  Math.max(0, props.steps.length - props.summaryLimit)
));
const nearby = computed(() => props.steps.slice(before.value, before.value + props.summaryLimit));

registerMessages({ 上一页: 'Previous page', 下一页: 'Next page', '第 {page} / {count} 页 · 共 {total} 项': 'Page {page} of {count} · {total} items' });
const pageLabel = computed(() => t('第 {page} / {count} 页 · 共 {total} 项')
  .replace('{page}', String(page.value + 1)).replace('{count}', String(count.value)).replace('{total}', String(props.steps.length)));

function open(): void {
  page.value = Math.floor(cursor.value / pageSize);
  expanded.value = true;
}
watch(count, value => { page.value = Math.max(0, Math.min(page.value, value - 1)); });
watch(() => props.visible, value => { if (!value) expanded.value = false; });
</script>

<template>
  <div class="step-strip" :data-summary-limit="summaryLimit">
    <button type="button" class="step-card" :title="currentName" :aria-label="label" @click="open">
      <span class="step-head">
        <strong>{{ title }}</strong><span>{{ cursor + 1 }}/{{ steps.length }}</span><span aria-hidden="true">›</span>
      </span>
      <span class="step-track" aria-hidden="true">
        <span v-for="step in steps" :key="step.id" :data-phase="step.phase" :data-appearance="step.appearance"
          :title="step.title + ' · ' + step.label" />
      </span>
      <span class="step-neighbors">
        <span v-for="step in nearby" :key="step.id" class="step-entry" :data-appearance="step.appearance"
          :aria-current="step.appearance === 'current' ? 'step' : undefined">
          <small class="step-number" aria-hidden="true">{{ step.appearance === 'done' ? '✓' : '' }}</small>
          <span :title="step.title">{{ step.title }}</span><small>{{ step.label }}</small>
        </span>
      </span>
    </button>
    <RunMonitorDialog :open="expanded" :title="title" @close="expanded = false">
      <ol class="step-timeline" :start="first + 1" role="list" :aria-label="title">
        <li v-for="(step, index) in currentPage" :key="step.id" :data-appearance="step.appearance"
          :aria-current="step.appearance === 'current' ? 'step' : undefined">
          <span class="timeline-marker" aria-hidden="true">{{ step.appearance === 'done' ? '✓' : '' }}</span>
          <span class="timeline-name"><small aria-hidden="true">{{ first + index + 1 }}</small>{{ step.title }}</span>
          <span class="timeline-status">{{ step.label }}</span>
        </li>
      </ol>
      <template #footer>
        <div class="step-pager">
          <span role="status">{{ pageLabel }}</span>
          <div>
            <button type="button" :disabled="page === 0" @click="page--">{{ t('上一页') }}</button>
            <button type="button" :disabled="page + 1 >= count" @click="page++">{{ t('下一页') }}</button>
          </div>
        </div>
      </template>
    </RunMonitorDialog>
  </div>
</template>

<style scoped>
.step-strip { min-width: 0; min-height: 0; }
.step-card {
  display: grid; grid-template-rows: auto auto minmax(0, 1fr); align-content: stretch; gap: 5px; width: 100%; height: 100%;
  min-width: 0; min-height: 0; padding: 10px 12px; border: 0; box-shadow: none; border-radius: 0; color: var(--text); background: transparent; text-align: start;
}
.step-head { display: grid; grid-template-columns: minmax(0, 1fr) auto auto; gap: 5px; font-size: 12px; line-height: 17px; }
.step-head span { color: var(--accent); font-variant-numeric: tabular-nums; }
.step-track { display: flex; gap: 2px; }
.step-track > span { flex: 1; min-width: 0; height: 3px; border-radius: var(--nx-radius-pill); background: var(--border-strong); opacity: .55; }
.step-track [data-appearance='done'] { background: var(--ok); opacity: .7; }
.step-track [data-appearance='current'] { background: var(--accent); opacity: 1; }
.step-track [data-appearance='failed'] { background: var(--bad); opacity: 1; }
.step-track [data-appearance='warning'] { background: var(--warning); opacity: 1; }
.step-neighbors { display: grid; grid-auto-rows: 18px; align-content: space-evenly; gap: 2px; }
.step-strip[data-summary-limit='2'] .step-neighbors { margin-top: 3px; gap: 4px; align-content: center; }
.step-strip[data-summary-limit='5'] .step-neighbors { align-content: center; }
.step-head { align-items: baseline; }
.step-entry small:last-child { font-size: 11px; line-height: inherit; }
.step-strip[data-summary-limit='5'] .step-neighbors { grid-auto-rows: 21px; margin-top: 5px; gap: 5px; }
.step-strip[data-summary-limit='5'] .step-entry { line-height: 21px; }
.step-card:hover { background: var(--panel-hover); }
.step-entry { display: grid; grid-template-columns: 2ch minmax(0, 1fr) auto; align-items: center; gap: 5px; font-size: 12px; line-height: 18px; color: var(--muted); }
.step-number { display: grid; place-items: center; width: 12px; height: 12px; border: 1px dashed var(--border-strong); border-radius: 50%; font-size: 9px; line-height: 1; }
.step-entry[data-appearance="done"] .step-number { border-style: solid; color: var(--muted); }
.step-entry[aria-current] .step-number { border: 2px solid var(--lane-accent, var(--accent)); border-left-color: var(--border); }
.step-entry[data-appearance="failed"] .step-number { border-color: var(--bad); }
@media (min-width: 768px) {
  .step-strip[data-summary-limit="3"] .step-card { gap: 8px; padding: 14px; }
  .step-strip[data-summary-limit="3"] .step-neighbors { grid-auto-rows: 26px; gap: 5px; }
}
@media (max-width: 767px) {
  .step-neighbors { grid-auto-rows: minmax(0,1fr); }
  .step-entry { font-size: 11px; gap: 3px; }
}
.step-entry > span { overflow: clip; text-overflow: ellipsis; white-space: nowrap; }
.step-entry[aria-current], .timeline-status { color: var(--text); }
.step-entry[aria-current] { color: var(--lane-accent, var(--accent)); font-weight: 700; }
.step-timeline { position: relative; list-style: none; padding: 0; margin: 0; }
.step-timeline li:not(:last-child)::after {
  position: absolute; inset-block-start: 50%; inset-inline-start: 16px; height: 100%; z-index: 1;
  pointer-events: none;
  width: 1px; background: var(--border-strong); content: '';
}
.step-timeline li {
  position: relative; display: grid; grid-template-columns: 20px minmax(0, 1fr) auto; align-items: center;
  gap: 10px; min-height: 48px; padding: 6px; border-radius: var(--nx-radius-sm);
}
.step-timeline li[aria-current] { background: var(--accent-soft); }
.timeline-marker {
  display: grid; place-items: center; z-index: 2; width: 20px; height: 20px; border: 1px dashed var(--border-strong);
  border-radius: 50%; background: var(--content-card); color: var(--muted); font-size: 11px;
}
.step-timeline [data-appearance='done'] .timeline-marker { border-style: solid; background: var(--muted-soft); }
.step-timeline [data-appearance='current'] .timeline-marker {
  border: 0; background: conic-gradient(from -45deg, var(--accent) 255deg, var(--border) 0);
}
.step-timeline [data-appearance='current'] .timeline-marker::before {
  width: 15px; height: 15px; border-radius: 50%; background: var(--content-card); content: '';
}
.step-timeline [data-appearance='warning'] .timeline-marker { border-color: var(--border-strong); }
.step-timeline [data-appearance='failed'] .timeline-marker { border-color: var(--bad); }
.timeline-name { overflow-wrap: anywhere; }
.timeline-name small { margin-inline-end: 6px; color: var(--muted); }
.timeline-status, .step-pager { font-size: 12px; color: var(--muted); }
.step-pager { display: flex; align-items: center; flex-wrap: wrap; justify-content: space-between; gap: 8px; width: 100%; }
.step-pager > div { display: flex; gap: var(--nx-action-gap); margin-inline-start: auto; }
.step-timeline li[aria-current] .timeline-status { color: var(--accent); }
@media (max-width: 767px), (pointer: coarse) {
  .step-pager button { min-height: 44px; }
}
</style>
