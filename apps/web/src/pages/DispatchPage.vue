<script setup lang="ts">
import { computed, ref, watch, onBeforeUnmount } from 'vue';
import type { AppStore } from '../app/store';
import { objectValue, arrayValue, ControlFailure } from '../control/client';
import { recordRow } from '../control/records';
import { errorMessage, t, registerMessages } from '../app/locale';
import ExtensionOutlet from '../extensions/ExtensionOutlet.vue';
import { clearInvalidField, markInvalidField, reportInvalidField } from '../components/form-validation';
import PageActions from '../components/PageActions.vue';
import DispatchActivity from './DispatchActivity.vue';
import { executionPreview, executionRun, type ExecutionPreview, type ActiveRun } from '../control/execution';
import { observationLabel, usePendingObservation } from './pending-observation';
import { ExecutionCommands } from './execution-commands';
import ExecutionPlan from './ExecutionPlan.vue';
import type { PlanTargetKind } from './execution-plan';
const props = defineProps<{ store: AppStore; visible: boolean }>();
const targetKind = ref<PlanTargetKind>('script');
const targetId = ref('');
const preview = ref<ExecutionPreview>();
const launchOpen = ref(false);
const planOpen = ref(false);
const busy = ref(false);
let planOwner: AbortController | undefined;
const commands = new ExecutionCommands(props.store);
const pending = computed(() => commands.state.pending);
const observation = usePendingObservation({
  key: () => pending.value?.id || '', visible: () => props.visible,
  allowed: () => props.store.can('operations.read'), busy: () => commands.state.sending,
  read: checkOperation, event: () => props.store.state.events
});
const confirmation = ref<ActiveRun>();
const active = ref<ActiveRun[]>([]);
const pendingStop = computed(() => pending.value?.kind === 'cancel' ? pending.value.target : undefined);
const startStatus = computed(() => {
  const command = pending.value;
  if (command?.kind === 'start' && commands.state.sending &&
      !active.value.some(run => run.operationId === command.id)) return t('正在提交运行请求…');
  const acceptedRunId = commands.state.acceptedRunId;
  if (acceptedRunId && props.store.can('records.read') && !active.value.some(run => run.runId === acceptedRunId))
    return t('运行请求已受理，正在等待宿主结果。');
  return '';
});
const targetField = ref<HTMLElement>();
const targetSelect = () => targetField.value?.querySelector<HTMLElement>('nexus-select');
watch([launchOpen, targetKind], () => {
  const field = targetSelect();
  if (field) clearInvalidField(field);
});
const readError = ref('');
registerMessages({
  新建运行: 'New run',
  选择运行目标: 'Select a run target',
  请选择脚本实例: 'Choose a script instance',
  请选择调度队列: 'Choose a dispatch queue',
  运行目标: 'Run target',
  脚本组队列: 'Script group queue',
  账号绑定: 'Account binding',
  选择目标: 'Choose a target',
  预览计划: 'Preview plan',
  开始运行: 'Start run',
  当前运行: 'Current run',
  请求取消: 'Request stop',
  活动运行与任务树: 'Active runs and task tree',
  任务报告: 'Task report',
  计划详情: 'Plan details',
  '正在检查运行计划…': 'Checking the run plan…',
  '正在提交运行请求…': 'Submitting the run…',
  '需要核对的运行': 'Runs that need review',
  '请在系统诊断中查看运行收尾或配置恢复状态。': 'Check run finalization or configuration recovery in system diagnostics.',
  暂无当前运行: 'No active run',
  '请求停止此运行？配置恢复可能仍需要时间。':
    'Request stopping this run? Configuration restoration may still take time.',
  '运行请求已受理，正在等待宿主结果。': 'Run accepted. Waiting for Host results.',
  '已提交停止请求；请等待宿主确认停止与配置恢复。':
    'Stop requested. Waiting for the Host to confirm stopping and restoring configuration.',
  '写入结果待确认，请先核实原操作。':
    'The write outcome is unknown. Check the original operation before continuing.',
  '无法确认原运行操作，请稍后再次查询。': 'Could not verify the original run request. Try checking again later.',
  查询操作状态: 'Check operation',
  日志来源: 'Log source',
  主任务: 'Main task',
  前置操作: 'Pre-hook',
  后置操作: 'Post-hook',
  '最终证据待运行记录提交后可用。': 'Final evidence is available after the run record is committed.',
  检查最终证据: 'Check final evidence',
  '最终证据读取失败。': 'Final evidence is unavailable.'
});
watch(targetKind, () => {
  targetId.value = '';
});
watch(
  [
    targetKind,
    targetId,
    () => props.store.state.automation?.catalogRevision,
    () => props.store.state.settings?.saved.revision
  ],
  () => {
    closePlan();
    preview.value = undefined;
  }
);
const options = computed(() => {
  const bundle = props.store.state.automation?.bundle;
  if (!bundle) return [];
  return bundle[targetKind.value === 'queue' ? 'queues' : 'scripts'];
});
function selection(): Record<string, unknown> {
  return {
    format: 'nexus.control.execution-selection',
    version: 1,
    expectedCatalogRevision: props.store.state.automation?.catalogRevision,
    expectedSettingsRevision: props.store.state.settings?.saved.revision,
    target: { kind: targetKind.value, [targetKind.value + 'Id']: targetId.value }
  };
}
function hasTarget(): boolean {
  if (targetId.value) return true;
  commands.state.error = '';
  const field = targetSelect();
  if (!field) return false;
  markInvalidField(field);
  return reportInvalidField(field, t(targetKind.value === 'queue' ? '请选择调度队列' : '请选择脚本实例'));
}
async function explain(): Promise<void> {
  if (busy.value || !hasTarget()) return;
  commands.state.error = '';
  preview.value = undefined;
  busy.value = true;
  planOpen.value = true;
  const selected = selection();
  const owner = new AbortController();
  planOwner = owner;
  try {
    const result = await props.store.client.query('/control/v1/execution/preview', selected, executionPreview, owner.signal);
    if (planOwner === owner && props.visible && JSON.stringify(selected) === JSON.stringify(selection())) preview.value = result;
  } catch (error) {
    if (planOwner === owner && props.visible) {
      closePlan();
      commands.state.error = error instanceof Error ? error.message : 'request_failed';
    }
  } finally {
    if (planOwner === owner) {
      planOwner = undefined;
      busy.value = false;
    }
  }
}
function closePlan(): void {
  planOwner?.abort();
  planOwner = undefined;
  busy.value = false;
  planOpen.value = false;
}
async function runSelected(): Promise<void> {
  if (busy.value || pending.value || !props.visible || !hasTarget()) return;
  const selected = selection();
  planOpen.value = false;
  if (await commands.start(selected)) {
    launchOpen.value = false;
    if (!props.store.can('records.read')) props.store.state.notice = t('运行请求已受理，正在等待宿主结果。');
    refreshActive();
  }
}
async function cancel(): Promise<void> {
  const selected = confirmation.value;
  if (!selected || pending.value) return;
  const target = active.value.find(run => run.runId === selected.runId && run.attemptId === selected.attemptId);
  if (!target?.canCancel || target.cancellationRequested) {
    confirmation.value = undefined;
    return;
  }
  if (await commands.cancel(target)) {
    confirmation.value = undefined;
    props.store.state.notice = t('已提交停止请求；请等待宿主确认停止与配置恢复。');
    refreshActive();
  }
}
async function checkOperation(): Promise<void> {
  const kind = pending.value?.kind;
  if (await commands.inspect()) {
    props.store.state.notice = t(kind === 'start' ? '运行请求已受理，正在等待宿主结果。' : '已提交停止请求；请等待宿主确认停止与配置恢复。');
    confirmation.value = undefined;
    refreshActive();
  }
}
let activeOwner: AbortController | undefined;
let refreshQueued = false;
let disposed = false;
function refreshActive(): void {
  if (disposed || !props.visible) return;
  refreshQueued = true;
  if (activeOwner) return;
  const controller = new AbortController();
  activeOwner = controller;
  void readActive(controller);
}
async function readActive(controller: AbortController): Promise<void> {
  try {
    while (refreshQueued && !controller.signal.aborted) {
      refreshQueued = false;
      await readActivity(controller.signal);
    }
  } finally {
    activeOwner = undefined;
    if (refreshQueued) refreshActive();
  }
}
async function readActivity(signal: AbortSignal): Promise<void> {
  try {
    const value = await props.store.client.read('/control/v1/execution/active', objectValue, signal);
    signal.throwIfAborted();
    active.value = arrayValue(value.items, executionRun);
    readError.value = '';
    const runId = commands.state.acceptedRunId;
    if (!runId) return;
    if (!active.value.some(run => run.runId === runId)) {
      if (!props.store.can('records.read')) return;
      try {
        await props.store.client.read('/control/v1/records/' + encodeURIComponent(runId),
          result => recordRow(result, runId), signal);
        signal.throwIfAborted();
      } catch (error) {
        if (error instanceof ControlFailure && error.status === 404) return;
        throw error;
      }
    }
    if (commands.state.acceptedRunId === runId) commands.state.acceptedRunId = undefined;
  } catch (error) {
    if (!signal.aborted) readError.value = error instanceof Error ? error.message : 'request_failed';
  }
}
watch([() => props.store.state.events?.executionRevision, () => props.store.state.preparationRevision], refreshActive);
watch(() => props.visible, visible => {
  if (visible) refreshActive();
  else {
    closePlan();
    launchOpen.value = false;
    activeOwner?.abort();
    refreshQueued = false;
    readError.value = '';
  }
}, { immediate: true });
onBeforeUnmount(() => {
  disposed = true;
  closePlan();
  refreshQueued = false;
  activeOwner?.abort();
});
</script>
<template>
  <PageActions :visible="visible && !!active.length">
    <button type="button" class="primary launch-run" :aria-label="t('新建运行')" @click="launchOpen = true">
      <nexus-icon name="plus" />{{ t('新建运行') }}
    </button>
  </PageActions>
  <nexus-modal :open.prop="visible && launchOpen && !planOpen" :title="t('新建运行')" @nexus-close="launchOpen = false">
    <section class="dispatch-targets">
    <div class="toolbar target-controls">
      <label>
        {{ t('目标类型') }}
        <FormSelect v-model="targetKind" :aria-label="t('目标类型')">
          <option value="script">{{ t('脚本实例') }}</option>
          <option value="queue">{{ t('调度队列') }}</option>
        </FormSelect>
      </label>
      <label ref="targetField">
        {{ t(targetKind === 'queue' ? '调度队列' : '脚本实例') }}
        <FormSelect v-model="targetId" :aria-label="t(targetKind === 'queue' ? '调度队列' : '脚本实例')">
          <option value="">{{ t(targetKind === 'queue' ? '（选择调度队列）' : '（选择脚本实例）') }}</option>
          <option v-for="item in options" :value="item.id">{{ item.name }}</option>
        </FormSelect>
      </label>
    </div>
    </section>
    <div slot="footer" class="launch-actions">
      <nexus-button
        :label="t('检查运行计划')"
        :disabled.prop="busy || !store.can('execution.preview')"
        @click="explain"
      />
      <nexus-button
        :label="pending?.kind === 'start' ? (observation === 'idle' ? t('正在提交…') : observationLabel(observation)) : t(targetKind === 'queue' ? '执行队列' : '执行脚本')"
        :busy.prop="pending?.kind === 'start' && (commands.state.sending || observation === 'checking')"
        tone="info"
        :disabled.prop="busy || !!pending || !store.can('execution.start')"
        @click="runSelected"
      />
    </div>
  </nexus-modal>
  <template v-if="visible">
    <nexus-toast v-if="!commands.state.sending && commands.state.error" class="dispatch-hint"
      :tone="pending ? 'warning' : 'danger'" :message.prop="errorMessage(commands.state.error)"
      @nexus-close="commands.state.error = ''" />
    <nexus-toast v-else-if="!launchOpen && pending && !commands.state.sending" tone="warning" :message.prop="observationLabel(observation)" />
    <nexus-toast v-else-if="!launchOpen && !pending && readError" tone="danger" :message.prop="errorMessage(readError)" />
  </template>
  <nexus-modal
    :open.prop="visible && planOpen"
    :title="t('运行计划检查')"
    size="wide"
    @nexus-close="closePlan"
  >
    <nexus-spinner v-if="busy" class="plan-feedback" :label="t('正在检查运行计划…')" />
    <ExecutionPlan
      v-else-if="preview"
      :preview="preview"
      :bundle="store.state.automation?.bundle"
      :target-name="options.find((item) => item.id === targetId)?.name || ''"
      :target-kind="targetKind"
      :target-id="targetId"
    />
  </nexus-modal>
  <ExtensionOutlet :store="store" target="execution.cards" :visible="visible" />
  <DispatchActivity :store="store" :runs="active" :visible="visible" :start-status="startStatus" @launch="launchOpen = true"
    :cancel-blocked="!!pending" :pending-stop="pendingStop" @cancel="confirmation = $event" />
  <nexus-confirm-dialog
    v-if="confirmation"
    :open.prop="visible"
    :title="t('取消运行')"
    :message="t('当前任务将被终止；如果这是调度队列，后续任务也不会继续执行。确定取消吗？')"
    :confirm-label.prop.camel="pending?.kind === 'cancel' ? (commands.state.sending ? t('正在取消…') : observationLabel(observation)) : t('取消运行')"
    :busy.prop="pending?.kind === 'cancel' && (commands.state.sending || observation === 'checking')"
    :confirm-disabled.prop.camel="pending?.kind === 'cancel'"
    tone="danger"
    @nexus-confirm="cancel"
    @nexus-cancel="confirmation = undefined"
    @nexus-close="confirmation = undefined"
  />
</template>
<style scoped>
.launch-run, .launch-actions { display: flex; align-items: center; gap: 8px; }
.launch-actions { gap: var(--nx-action-gap); justify-content: end; flex-wrap: wrap; width: 100%; }
.target-controls, .target-controls label { display: grid; gap: 8px; min-width: 0; }
.target-controls { grid-template-columns: minmax(0,1fr); gap: 18px; margin: 0; }
.target-controls label { gap: var(--nx-form-label-gap); font-size: 12px; font-weight: 600; color: var(--muted); }
.dispatch-hint { font-size: 13px; line-height: 1.6; }
</style>
