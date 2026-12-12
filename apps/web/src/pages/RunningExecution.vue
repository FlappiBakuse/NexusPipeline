<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import type { AppStore } from '../app/store';
import { currentStep, type ActiveRun } from '../control/execution';
import type { LiveLogs } from '../control/live-logs';
import LiveLogPanel from '../components/LiveLogPanel.vue';
import LiveScreenshotPanel from '../components/LiveScreenshotPanel.vue';
import { readLiveScreenshot } from '../control/live-screenshot';
import ExtensionOutlet from '../extensions/ExtensionOutlet.vue';
import RunStepStrip from './RunStepStrip.vue';
import { t, registerMessages } from '../app/locale';
import { runPhase, runAttempt, runPhaseTone, runMonitorTask, runProgress, runScriptName, runTitle, type RunMonitorStep } from './execution-text';

const props = defineProps<{ store: AppStore; run: ActiveRun; visible: boolean; split: boolean; cancelling: boolean; cancelBlocked: boolean }>();
const emit = defineEmits<{ cancel: [run: ActiveRun] }>();
const current = computed(() => currentStep(props.run));
const liveStep = computed(() => {
  const step = current.value;
  return step && !['pending', 'restored', 'skipped', 'notExecuted'].includes(step.phase) ? step : undefined;
});
const bundle = computed(() => props.store.state.automation?.bundle);
const queue = computed(() => props.run.display?.targetKind === 'queue');
const progress = computed(() => runProgress(props.run));
const stopping = computed(() => props.cancelling || props.run.cancellationRequested || props.run.phase === 'stopping');
function stepLabel(scriptId: string, userId: string | null): string {
  const script = bundle.value?.scripts.find(item => item.id === scriptId)?.name || scriptId;
  const user = bundle.value?.users.find(item => item.id === userId)?.name;
  return user ? script + ' · ' + user : script;
}
const intakeAllowed = computed(() => !!liveStep.value && !stopping.value
  && props.store.can('media.preview.grant') && ['preparing', 'running'].includes(props.run.phase));
const queueSteps = computed<RunMonitorStep[]>(() => queue.value ? props.run.steps.map(step => ({
  id: step.stepId,
  title: stepLabel(step.scriptId, step.userId ?? null),
  label: runPhase(step.phase === 'restored' ? 'completed' : step.phase),
  phase: step.phase,
  appearance: step.phase === 'restored' || step.phase === 'skipped' ? 'done'
    : step === liveStep.value ? 'current' : 'pending'
})) : []);
const taskSteps = computed(() => current.value?.tasks.filter(task => task.isEnabled).map(runMonitorTask) ?? []);
const hasBothSteps = computed(() => !!(queueSteps.value.length && taskSteps.value.length));
const summaryLimit = computed(() => !props.split ? 3 : hasBothSteps.value ? 2 : 5);
const startedAt = computed(() => {
  const times = props.run.steps.flatMap(step => step.invocations?.map(item => Date.parse(item.startedAt ?? '')) ?? []);
  return Math.min(...times.filter(Number.isFinite));
});
const clock = ref(Date.now());
watch([startedAt, () => props.visible], ([start, visible], _, cleanup) => {
  if (!visible || !Number.isFinite(start)) return;
  let timer: ReturnType<typeof setTimeout> | undefined;
  function tick() {
    clearTimeout(timer);
    if (document.hidden) return;
    clock.value = Date.now();
    timer = setTimeout(tick, 1000 - Math.max(0, clock.value - start) % 1000);
  }
  document.addEventListener('visibilitychange', tick);
  tick();
  cleanup(() => {
    clearTimeout(timer);
    document.removeEventListener('visibilitychange', tick);
  });
}, { immediate: true });
const elapsed = computed(() => {
  if (!Number.isFinite(startedAt.value)) return '';
  const seconds = Math.max(0, Math.floor((clock.value - startedAt.value) / 1000));
  return [Math.floor(seconds / 3600), Math.floor(seconds / 60) % 60, seconds % 60]
    .map(n => String(n).padStart(2, '0')).join(':');
});
const identity = computed(() =>
  liveStep.value
    ? { runId: props.run.runId, attemptId: props.run.attemptId, stepId: liveStep.value.stepId }
    : undefined
);
const subscribeLog: LiveLogs['subscribe'] = (key, listener) => props.store.logs.subscribe(key, listener);
const readScreenshot = (signal: AbortSignal) => readLiveScreenshot(props.store.client, props.store.media, props.run, signal);
registerMessages({
  手动: 'Manual',
  自动: 'Automatic',
  取消运行: 'Cancel run',
  第: 'Attempt',
  次: '',
  查看全部队列步骤: 'View all queue steps', 查看全部任务步骤: 'View all task steps',
  任务步骤: 'Task steps', 通用脚本: 'General script',
  队列步骤进度: 'Queue step progress',
  '正在停止…': 'Stopping…'
});
</script>

<template>
  <article class="running-item" :data-run-id="run.runId" :data-split="split">
    <header>
      <div class="run-heading">
        <strong :title="runTitle(run)">{{ runTitle(run) }}</strong>
        <div class="run-meta">
          <b class="phase" :data-tone="runPhaseTone(run.phase)">{{ runPhase(run.phase) }}</b>
          <span>{{ t(queue ? '调度队列' : taskSteps.length ? '脚本实例' : '通用脚本') }}<template v-if="run.display">
            · {{ t(run.display.mode === 'auto' ? '自动' : '手动') }}</template></span>
          <time v-if="elapsed">{{ elapsed }}</time>
          <span class="attempt">{{ runAttempt(run) }}</span>
        </div>
      </div>
      <strong class="progress-value">{{ progress }}%</strong>
      <button v-if="run.phase !== 'reconciliationRequired'" class="danger" type="button"
        :disabled="cancelBlocked || stopping || !run.canCancel || !store.can('execution.cancel')"
        @click="emit('cancel', run)"><span aria-hidden="true">□</span> {{ t(stopping ? '正在停止…' : '取消运行') }}</button>
    </header>
    <progress class="run-progress" :value="progress" max="100" :aria-label="t('运行进度')" />

    <div class="running-content">
        <div class="running-overview" :data-steps="!!(queueSteps.length || taskSteps.length)">
          <div v-if="queueSteps.length || taskSteps.length" class="running-steps" :data-both="hasBothSteps">
            <RunStepStrip v-if="queueSteps.length" class="run-steps" :title="t('队列步骤进度')" :current-name="runScriptName(run, bundle?.scripts)" :label="t('查看全部队列步骤')"
              :steps="queueSteps" :visible="visible" :summary-limit="summaryLimit" />
            <RunStepStrip v-if="taskSteps.length" :title="t('任务步骤')" :label="t('查看全部任务步骤')"
              :steps="taskSteps" :visible="visible" :summary-limit="summaryLimit" />
          </div>
          <LiveScreenshotPanel :key="run.attemptId + '/' + (current?.stepId ?? '') + '/' + (current?.invocationOrdinal ?? 0)"
            :read="readScreenshot" :visible="visible" :allowed="intakeAllowed" />
        </div>
        <LiveLogPanel :key="(current?.stepId || '') + '/' + (current?.invocationOrdinal || 0)"
          :subscribe="subscribeLog" v-bind="identity && run.phase !== 'reconciliationRequired' ? { identity } : {}"
          :roles="liveStep?.logRoles || []" :visible="visible" />
    </div>
    <ExtensionOutlet :store="store" target="execution.running.badges" :visible="visible"
      :run-id="run.runId" :attempt-id="run.attemptId" />
  </article>
</template>

<style scoped>
.running-item { flex: 1; display: flex; flex-direction: column; min-width: 0; min-height: 0; }
header { display: flex; align-items: center; gap: 12px; min-width: 0; }
.run-heading { min-width: 0; flex: 1; }
.run-heading > strong, .run-meta span { display: block; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.run-heading > strong { font-size: 18px; line-height: 26px; }
.run-meta { display: flex; align-items: center; gap: 8px; margin-top: 4px; color: var(--muted); font-size: 12px; line-height: 18px; }
.phase, .progress-value { color: var(--lane-accent, var(--accent)); white-space: nowrap; }
.phase { font-weight: 600; }
.phase::before { display: inline-block; content: ''; width: 6px; height: 6px; border-radius: 50%; background: currentColor; margin-inline-end: 5px; }
.phase[data-tone="warning"] { color: var(--warn); }
.phase[data-tone="danger"] { color: var(--bad); }
time, .progress-value { font-variant-numeric: tabular-nums; }
.progress-value { font-size: 18px; line-height: 26px; }
header button { flex: none; min-height: var(--nx-control-height, 40px); padding-inline: 12px; font-size: 13px; box-shadow: none; }
.run-progress { margin-top: 12px; flex: none; width: 100%; height: 3px; accent-color: var(--lane-accent, var(--accent)); }
.run-progress::-webkit-progress-bar { background: var(--border); border-radius: var(--nx-radius-pill); }
.run-progress::-webkit-progress-value { background: var(--lane-accent, var(--accent)); border-radius: inherit; }
.run-progress { appearance: none; border: 0; }
.running-content { display: grid; flex: 1; min-height: 0; grid-template-columns: minmax(0,1fr) minmax(0,1.06fr); gap: var(--workspace-card-gap); margin-top: 12px; }
.running-overview { display: grid; grid-template-rows: minmax(0,1fr) 152px; min-width: 0; min-height: 0; gap: var(--workspace-card-gap); }
.running-overview .screenshot-panel { grid-row: 1; }
.running-overview[data-steps='false'] { grid-template-rows: minmax(0,1fr); }
.running-steps { display: grid; grid-auto-rows: minmax(0,1fr); min-width: 0; min-height: 0; border-radius: var(--nx-radius-md); overflow: clip; background: color-mix(in srgb, var(--log-bg) 78%, var(--panel)); }
.running-item[data-split='false'] .running-steps[data-both='true'] { grid-template-columns: repeat(2,minmax(0,1fr)); }
.running-item[data-split='true'] .running-content { grid-template-columns: minmax(0,1fr); grid-template-rows: 174px minmax(0,1fr); }
.running-item[data-split='true'] .running-overview { grid-template-columns: minmax(0,1.2fr) minmax(0,1fr); grid-template-rows: minmax(0,1fr); }
.running-item[data-split='true'] .running-overview .screenshot-panel { grid-column: 1; }
.running-item[data-split='true'] .running-steps { grid-column: 2; grid-row: 1; }
.running-item[data-split='true'] .step-strip + .step-strip { border-top: 1px solid var(--border); }
.running-item[data-split='false'] .running-steps { min-height: 96px; }
.running-item[data-split='false'] .step-strip + .step-strip { border-inline-start: 1px solid var(--border); }
.running-item[data-split='true'] .running-overview[data-steps='false'] { grid-template-columns: minmax(0,1fr); }
@media (max-width: 767px) {
  header { gap: 8px; }
  header button { min-height: 44px; }
  .run-heading > strong, .progress-value { font-size: 15px; line-height: 21px; }
  .run-meta { font-size: 11px; gap: 6px; }
  .run-meta .attempt { display: none; }
  .run-progress { margin-top: 8px; }
  .running-content { grid-template-columns: minmax(0,1fr); grid-template-rows: auto minmax(0,1fr); gap: 12px; margin-top: 10px; }
  .running-overview { grid-template-rows: clamp(104px, 18dvh, 158px) 118px; gap: 12px; }
  .running-overview[data-steps='false'] { grid-template-rows: clamp(155px, 26vh, 220px); }
}
@media (max-width: 767px) and (max-height: 710px) {
  .running-overview { grid-template-rows: 90px 110px; }
}
</style>
