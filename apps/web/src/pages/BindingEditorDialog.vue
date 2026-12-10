<script setup lang="ts">
import { computed, reactive, useId, watch } from 'vue';
import { arrayValue, booleanValue, ControlFailure, enumValue, integerValue, objectValue, stringValue } from '../control/client';
import { automationOutcomeUnknown } from '../control/automation';
import { observationLabel, usePendingObservation } from './pending-observation';
import { createIdentity } from '../control/identity';
import type { AutomationStore } from '../app/store';
import { registerMessages, t } from '../app/locale';
import { configurationDrafts } from '../app/editor-drafts';
import ExtensionOutlet, { useSurfaceAvailability } from '../extensions/ExtensionOutlet.vue';

registerMessages({
  '启用额外模拟任务': 'Enable the extra simulated task',
  打开编辑器: 'Open editor',
  '请选择要绑定的配置。': 'Choose the configuration to bind.',
  '正在打开脚本程序…': 'Opening the script program…',
  '主程序已启动。请在脚本程序中完成修改，回到这里保存为快照。取消将恢复原配置。':
    'The main program has started. Finish your changes there, then return here to save a snapshot. Cancel to restore the original configuration.',
  '点击「继续编辑」重新打开脚本程序，或取消本次修改。':
    'Select Continue editing to reopen the script program, or cancel this edit.',
  '继续编辑': 'Continue editing',
  '打开中…': 'Opening…',
  '正在继续编辑…': 'Resuming editing…',
  '编辑器打开已中断，可重新打开。': 'Opening the editor was interrupted. You can reopen it.',
  '继续编辑已中断，可重新打开编辑器。': 'Resuming was interrupted. You can reopen the editor.',
  '保存并绑定此配置': 'Save and bind this configuration',
  '将绑定更换为以下配置。请确认保存。': 'The binding will switch to the configuration below. Confirm to save.',
  '只能保留一个配置。请移除多余配置后再保存。': 'Only one configuration can be kept. Remove the extra configurations before saving.',
  '此配置的启动名称与安装目录中的另一套配置重复。请更改名称后再保存。': 'This configuration has the same launch name as another installed configuration. Change its name before saving.',
  '请保留一个配置后再保存。': 'Keep one configuration before saving.',
  '请先在脚本程序中创建一套配置，再重新打开编辑。': 'Create a configuration in the script program and open the editor again.',
  '请检查脚本目录与上游程序是否完整。': 'Check the script directory and installed program.',
  '请在 Host 本机打开脚本程序。': 'Open the script program on the Host machine.',
  '脚本实例配置丢失。请在脚本程序中重新创建配置，或导入可用的备份。':
    'This script instance lost its configuration. Recreate it in the script program or import an available backup.',
  '此脚本实例的配置还在恢复。请在设置中的诊断查看原因。':
    'This script instance still has configuration recovery pending. See diagnostics in Settings.',
  '保留到草稿': 'Keep in draft',
  '已保留到草稿，请保存账号。': 'Kept in the draft. Save the account to apply it.',
  '在脚本程序中修改配置，再回到这里保留到草稿。保存账号后配置才会生效。':
    'Edit the configuration in the script program, then keep it in the draft. Save the account to apply it.'
});

const props = defineProps<{ store: AutomationStore; bindingId: string; bindingRevision: number; scriptRevision: number;
  extensionId: string | undefined; visible: boolean;
  draftBinding?: { userId: string; scriptId: string; scriptRevision: number; candidateId?: string } }>();
const emit = defineEmits<{ close: []; changed: []; draftCandidate: [id: string] }>();
const base = '/control/v1/configuration/editor/';
const simulationTaskId = useId();
type Session = ReturnType<typeof readSession>;
type Option = { id: string; title: string };
type Pending = Readonly<{
  action: 'open' | 'save' | 'cancel' | 'resume';
  id: string;
  route: string;
  body: Readonly<Record<string, unknown>>;
  draft: boolean;
  sessionId?: string;
  authority: AbortSignal;
}>;
const managed = useSurfaceAvailability('automation.binding.editor', () => props.extensionId);
const configuration = configurationDrafts(props.store, props.bindingId);
const scope = configuration.child('binding-editor');
const state = scope.retain('session', () => {
  const value = reactive({
    session: null as Session | null, pending: null as Pending | null, options: [] as Option[],
    candidate: '', issue: '', busy: false, canResume: false
  });
  scope.guardCancel(() => !value.session && !value.pending && !value.busy);
  return value;
});
const current = (operation: Pending) => !operation.authority.aborted && !scope.signal.aborted &&
  state.pending?.id === operation.id;
const observation = usePendingObservation({
  key: () => state.pending && current(state.pending) ? state.pending.id : '',
  visible: () => props.visible && !managed.value,
  allowed: () => props.store.can('operations.read') && props.store.can('configuration.native.open'),
  busy: () => state.busy,
  read: observe,
  event: () => props.store.state.events?.mutationSequence
});
const awaitingResult = computed(() => !!state.pending && !state.busy);
const confirming = computed(() => awaitingResult.value && observation.value === 'checking');
const recovering = computed(() => ['configuration_original_lost', 'configuration_recovery_pending'].includes(state.issue));
const feedback = computed(() => awaitingResult.value ? observationLabel(observation.value) :
  state.issue && state.issue !== 'configuration_editor_confirm_replacement' ? message(state.issue) : '');

function readSession(value: unknown) {
  const row = objectValue(value);
  return { id: stringValue(row.sessionId), revision: integerValue(row.revision),
    phase: enumValue(stringValue(row.phase).toLowerCase(), ['prepared', 'editing', 'saved', 'cancelled']),
    completionOperationId: row.completionOperationId == null ? undefined : stringValue(row.completionOperationId),
    simulationExtraTask: row.simulationExtraTask == null ? undefined : booleanValue(row.simulationExtraTask) };
}

function readOptions(value: unknown) {
  return arrayValue(value, item => {
    const row = objectValue(item);
    return { id: stringValue(row.id), title: stringValue(row.title) };
  });
}

function message(code: string): string {
  const messages: Record<string, string> = {
    configuration_editor_confirm_replacement: '将绑定更换为以下配置。请确认保存。',
    configuration_editor_multiple_profiles: '只能保留一个配置。请移除多余配置后再保存。',
    configuration_editor_run_identity_ambiguous: '此配置的启动名称与安装目录中的另一套配置重复。请更改名称后再保存。',
    configuration_editor_profile_required: '请保留一个配置后再保存。',
    configuration_editor_existing_profile_required: '请先在脚本程序中创建一套配置，再重新打开编辑。',
    configuration_editor_program_required: '请检查脚本目录与上游程序是否完整。',
    configuration_editor_local_required: '请在 Host 本机打开脚本程序。',
    configuration_editor_open_interrupted: '编辑器打开已中断，可重新打开。',
    configuration_editor_resume_interrupted: '继续编辑已中断，可重新打开编辑器。',
    configuration_original_lost: '脚本实例配置丢失。请在脚本程序中重新创建配置，或导入可用的备份。',
    configuration_recovery_pending: '此脚本实例的配置还在恢复。请在设置中的诊断查看原因。'
  };
  return t(messages[code] || code);
}

function open(candidate?: string): void {
  if (!props.store.can('configuration.native.open')) {
    state.issue = 'configuration_editor_local_required';
    return;
  }
  const id = createIdentity(), draft = props.draftBinding;
  submit('open', id, base + 'open-binding', {
    sessionId: id, bindingId: props.bindingId, expectedBindingRevision: props.bindingRevision,
    expectedScriptRevision: props.scriptRevision, candidateId: candidate,
    draft: draft ? Object.freeze({ userId: draft.userId, scriptId: draft.scriptId }) : undefined,
    draftCandidateId: draft?.candidateId
  });
}

function submit(action: Pending['action'], id: string, route: string, body: Record<string, unknown>): void {
  if (state.pending || state.busy) return;
  const sessionId = action === 'open' ? undefined : state.session?.id;
  void send(Object.freeze({ action, id, route, body: Object.freeze(body), draft: !!props.draftBinding,
    sessionId, authority: props.store.client.authoritySignal }));
}

function decode(operation: Pending, value: unknown) {
  const { action, id, sessionId, body } = operation;
  const row = objectValue(value);
  if (action === 'open') {
    const session = row.session == null ? null : readSession(row.session);
    if (session && session.phase !== 'editing') throw new TypeError('native_editor_result_invalid');
    return { session, options: readOptions(row.options), canResume: booleanValue(row.canResume),
      issue: row.issue == null ? '' : stringValue(row.issue), draftCandidate: undefined };
  }
  if (action === 'save') {
    const session = readSession(row.session);
    const inspection = row.inspection == null ? null : objectValue(row.inspection);
    const draftCandidate = row.draftCandidate == null ? undefined : stringValue(row.draftCandidate);
    const expected = Number(body.expectedSessionRevision);
    if (session.id !== sessionId || (inspection
      ? session.phase !== 'editing' || session.revision !== expected || draftCandidate !== undefined
      : session.revision !== expected + 1 || session.completionOperationId !== id ||
        (operation.draft ? session.phase !== 'cancelled' || draftCandidate !== id : session.phase !== 'saved' || !!draftCandidate)))
      throw new TypeError('native_editor_result_invalid');
    return { session, canResume: booleanValue(row.canResume), draftCandidate,
      issue: inspection?.issue == null ? '' : stringValue(inspection.issue), options: inspection ? readOptions(inspection.options) : [] };
  }
  const session = readSession(row);
  if (action === 'resume') {
    if (session.id !== id || (session.phase !== 'editing' && session.phase !== 'cancelled'))
      throw new TypeError('native_editor_result_invalid');
    if (session.phase === 'cancelled') return { session: null, canResume: false, options: [],
      issue: 'configuration_editor_resume_interrupted', draftCandidate: undefined };
  } else if (session.id !== sessionId || session.phase !== 'cancelled' ||
    session.revision !== Number(body.expectedSessionRevision) + 1) throw new TypeError('native_editor_result_invalid');
  return { session, canResume: false, options: [], issue: '', draftCandidate: undefined };
}

function adopt(operation: Pending, result: ReturnType<typeof decode>): void {
  if (!current(operation)) return;
  state.session = result.session;
  state.canResume = result.canResume;
  state.options = result.options;
  state.issue = result.issue;
  state.candidate = '';
  state.pending = null;
  if (result.draftCandidate) emit('draftCandidate', result.draftCandidate);
  if (state.session && ['saved', 'cancelled'].includes(state.session.phase)) {
    const saved = state.session.phase === 'saved';
    state.session = null;
    if (saved) { configuration.changed(); emit('changed'); }
    emit('close');
  }
}

async function send(operation: Pending): Promise<void> {
  if (state.busy || state.pending) return;
  state.busy = true; state.pending = operation;
  if (operation.action === 'open') state.issue = '';
  try {
    adopt(operation, await props.store.client.write(operation.route, operation.body,
      value => decode(operation, value), operation.id, operation.authority));
  } catch (error) {
    if (!current(operation) || automationOutcomeUnknown(error)) return;
    state.pending = null;
    if (operation.action === 'save' && error instanceof ControlFailure && error.code === 'configuration_draft_missing') {
      state.session = null; state.canResume = false; state.options = [];
    }
    state.issue = error instanceof Error ? error.message : '操作失败，请重试。';
  } finally { state.busy = false; }
}

async function observe(): Promise<void> {
  const operation = state.pending;
  if (!operation || !current(operation)) return;
  const result = await props.store.client.query(base + 'results/' + operation.id,
    { action: operation.action, sessionId: operation.sessionId, request: operation.body }, value => {
      const response = objectValue(value);
      if (response.operationId !== operation.id || response.action !== operation.action)
        throw new TypeError('native_editor_result_invalid');
      return decode(operation, response.result);
    }, operation.authority);
  adopt(operation, result);
}

function busyFor(action: Pending['action']): boolean {
  return state.pending?.action === action && (state.busy || confirming.value);
}
function actionLabel(action: Pending['action'], label: string): string {
  if (state.pending?.action !== action) return t(label);
  if (!state.busy) return observationLabel(observation.value);
  return t({ open: '打开中…', save: '保存中…', cancel: '正在取消…', resume: '正在继续编辑…' }[action]);
}

function finish(action: Exclude<Pending['action'], 'open'>, candidate?: string): void {
  const session = state.session;
  if (!session) return;
  const id = createIdentity(), endpoint = base + session.id + '/';
  const revision = { expectedSessionRevision: session.revision };
  if (action === 'save') submit(action, id, endpoint + 'save-binding', {
    ...revision, operationId: id, candidateId: candidate, simulationExtraTask: session.simulationExtraTask
  });
  else if (action === 'resume') submit(action, id, endpoint + 'resume-binding', { ...revision, nextSessionId: id });
  else submit(action, id, endpoint + 'cancel',
    { ...revision, format: 'nexus.control.native-editor-finish', version: 1, operationId: id });
}

watch(() => [props.visible, managed.value] as const, ([visible]) => {
  if (visible && !managed.value && !state.busy && !state.pending && !state.session) open();
}, { immediate: true });
</script>

<template>
  <nexus-modal :open.prop="visible" :locked.prop="state.busy" :title="t('编辑配置')" :size="managed ? 'wide' : 'normal'"
    @nexus-close="emit('close')">
    <ExtensionOutlet v-if="managed" target="automation.binding.editor" :store="store" :visible="visible"
      :entity-id="bindingId" :extension-ids="extensionId ? [extensionId] : []" :draft-binding="draftBinding"
      @draft-candidate="emit('draftCandidate', $event)" />
    <template v-else>
      <p v-if="visible && recovering" role="alert">{{ feedback }}</p>
      <p v-else-if="visible && awaitingResult" role="status">{{ feedback }}</p>
      <nexus-toast v-else-if="visible && !state.busy && feedback" tone="danger" :message.prop="feedback" />
      <fieldset v-if="!state.session && state.options.length && !state.pending" data-surface="raised">
        <legend>{{ t('请选择要绑定的配置。') }}</legend>
        <div v-for="option in state.options" :key="option.id">
          <label><input v-model="state.candidate" type="radio" :name="'configuration-' + bindingId" :value="option.id" />
            {{ option.title }}</label>
        </div>
      </fieldset>
      <template v-if="state.session">
        <div v-if="state.session.simulationExtraTask !== undefined">
          <input :id="simulationTaskId" v-model="state.session.simulationExtraTask" type="checkbox" name="simulationExtraTask"
            :disabled="!!state.pending" />
          <label :for="simulationTaskId">{{ t('启用额外模拟任务') }}</label>
        </div>
        <template v-else>
          <p v-if="state.issue === 'configuration_editor_confirm_replacement'">{{ message(state.issue) }}</p>
          <p v-else-if="state.canResume">{{ t('点击「继续编辑」重新打开脚本程序，或取消本次修改。') }}</p>
          <p v-else>{{ t(draftBinding ? '在脚本程序中修改配置，再回到这里保留到草稿。保存账号后配置才会生效。' :
            '主程序已启动。请在脚本程序中完成修改，回到这里保存为快照。取消将恢复原配置。') }}</p>
        </template>
        <ul v-if="state.options.length"><li v-for="option in state.options" :key="option.id">{{ option.title }}</li></ul>
      </template>
    </template>
      <template v-if="state.session">
        <button slot="footer" type="button" :disabled="!!state.pending" :aria-busy="busyFor('cancel') || undefined"
          @click="finish('cancel')">{{ actionLabel('cancel', '取消') }}</button>
        <button v-if="state.canResume || state.pending?.action === 'resume'" slot="footer" type="button"
          :disabled="!!state.pending" :aria-busy="busyFor('resume') || undefined"
          @click="finish('resume')">{{ actionLabel('resume', '继续编辑') }}</button>
        <button v-if="state.issue === 'configuration_editor_confirm_replacement'" slot="footer" type="button" class="primary"
          :disabled="!!state.pending" :aria-busy="busyFor('save') || undefined"
          @click="finish('save', state.options[0]?.id)">{{ actionLabel('save', draftBinding ? '保留到草稿' : '保存并绑定此配置') }}</button>
        <button v-else-if="!state.canResume" slot="footer" type="button" class="primary"
          :disabled="!!state.pending" :aria-busy="busyFor('save') || undefined"
          @click="finish('save')">{{ actionLabel('save', draftBinding ? '保留到草稿' : '保存') }}</button>
      </template>
      <button v-else-if="state.options.length || state.pending?.action === 'open'" slot="footer" type="button" class="primary"
        :disabled="!!state.pending || !state.candidate" :aria-busy="busyFor('open') || undefined"
        @click="open(state.candidate)">{{ actionLabel('open', '打开编辑器') }}</button>
      <button v-else-if="state.issue && !managed" slot="footer" type="button" @click="open()">{{ t('打开编辑器') }}</button>
  </nexus-modal>
</template>
