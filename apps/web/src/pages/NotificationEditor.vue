<script setup lang="ts">
import { fieldHelp as vHelp } from '../components/form-validation';
import { createIdentity } from '../control/identity';
import { computed, onBeforeUnmount, reactive, ref, toRefs, watch } from 'vue';
import { draftPresentation, draftDirective as vDraft } from '../app/draft-presentation';
import NotificationFields from './NotificationFields.vue';
import { invalidNotificationFields, NotificationCredentials, NotificationCommands, type NotificationSession, type NotificationEditorPort } from './notification-commands';
import { observationLabel, usePendingObservation } from './pending-observation';
import { clearInvalidField, markInvalidField, validateForm } from '../components/form-validation';
import { t } from '../app/locale';
import { copyDraft } from '../app/editor-drafts';
import { notificationTestMessage } from './notification-messages';
import {
  newNotification,
  type NotificationCatalog,
  type NotificationChannel,
  type NotificationTask,
  type SecretField
} from './notification-types';

const props = defineProps<{
  port: NotificationEditorPort;
  task: NotificationTask | null;
  channel: NotificationChannel;
  catalogRevision: number;
  tasks: NotificationCatalog['tasks'];
  footer: string;
  visible: boolean;
}>();

const emit = defineEmits<{ close: []; saved: [catalog?: NotificationCatalog] }>();
const panel = ref<HTMLElement>();
const port = props.port;
const presentation = draftPresentation(port.drafts.child('host-form'), !!props.task, () => dirty.value || !!session.pending);
const savedDraft = port.readDraft();
const initial = props.task
  ? {
      name: props.task.name,
      remark: props.task.remark,
      kind: props.task.kind,
      isEnabled: props.task.isEnabled,
      configuration: copyDraft(props.task.configuration)
    }
  : newNotification(props.channel);
const session = reactive(
  savedDraft && typeof savedDraft.baseline === 'string'
    ? savedDraft
    : {
        draft: initial,
        baseline: JSON.stringify(initial),
        catalogRevision: props.catalogRevision,
        taskRevision: props.task?.revision ?? 0,
        taskId: props.task?.id || createIdentity(),
        pending: '',
        pendingAction: '',
        busy: false,
        error: '',
        notice: '',
        conflict: false
      }
) as NotificationSession;
port.keepDraft(session);
port.drafts.retain('pending-guard', () => {
  port.drafts.guardCancel(() => !session.pending && !session.busy);
  return {};
});
const { draft, baseline, pending, busy, error, notice } = toRefs(session);
defineExpose({ busy, pending });
let alive = true;
const observationOwner = new AbortController();
let latestRead: AbortController | undefined;
const credentials = new NotificationCredentials(
  port,
  props.task?.id,
  () => draft.value,
  () => session.catalogRevision,
  (message) => {
    error.value = message;
  }
);
const commands = new NotificationCommands(port, session, credentials, !!props.task, () => {
  const invalid = invalidNotificationFields(draft.value, session.taskId, props.tasks);
  panel.value?.querySelectorAll<HTMLElement>('[data-notification-input]').forEach(field => {
    if (invalid.some(name => name === field.dataset.notificationInput)) markInvalidField(field);
    else clearInvalidField(field);
  });
  return validateForm(panel.value);
});
const credentialsReady = computed(() => credentials.view.ready);
const values = computed(() => credentials.view.values);
const configured = computed(() =>
  Object.fromEntries(credentials.view.statuses.map((item) => [item.field, item.isConfigured]))
);
const dirty = computed(() => JSON.stringify(draft.value) !== baseline.value || credentials.dirty);
const loadCredentials = (id: string) => credentials.read(id);
const editSecret = (field: SecretField, value: string) => credentials.edit(field, value);
watch(
  [dirty, pending],
  ([edited, operation]) => port.markDirty(edited || !!operation),
  { immediate: true, flush: 'sync' }
);
if (props.task && !credentialsReady.value) void loadCredentials(props.task.id);
onBeforeUnmount(() => {
  alive = false;
  observationOwner.abort();
  latestRead?.abort();
  credentials.dispose();
  if (!dirty.value && !pending.value && !busy.value) port.removeDraft('disposed');
});

async function save(): Promise<void> {
  const saved = await commands.save();
  if (saved && alive && port.current()) emit('saved', saved);
}
async function checkPending(): Promise<void> {
  const saved = await commands.checkPending(observationOwner.signal);
  if (saved && alive && port.current()) emit('saved', saved);
}
const observation = usePendingObservation({
  key: () => pending.value, visible: () => props.visible && alive && port.current(),
  allowed: () => port.can('notifications.read') && (session.pendingAction === 'test' || port.can('operations.read')),
  busy: () => busy.value, read: checkPending
});
function caption(action: 'test' | 'save', label: string): string {
  if (session.pendingAction !== action) return t(label);
  return observation.value === 'idle' ? t(action === 'save' ? '保存中…' : '提交测试中…') : observationLabel(observation.value);
}
async function loadLatest(): Promise<void> {
  if (!alive || !port.current() || pending.value || busy.value) return;
  const owner = new AbortController();
  latestRead = owner;
  busy.value = true;
  try {
    const latest = await port.readCatalog(owner.signal);
    if (owner.signal.aborted || !port.current()) return;
    const task = latest.tasks.find((item) => item.id === session.taskId);
    if (props.task && !task) {
      error.value = '通知任务已删除，当前草稿已保留。';
      return;
    }
    if (task) {
      draft.value = {
        name: task.name,
        remark: task.remark,
        kind: task.kind,
        isEnabled: task.isEnabled,
        configuration: copyDraft(task.configuration)
      };
      baseline.value = JSON.stringify(draft.value);
      presentation.saved();
      session.taskRevision = task.revision;
    }
    session.catalogRevision = latest.revision;
    session.conflict = false;
    error.value = '';
    credentials.clear();
    if (task) await loadCredentials(task.id);
  } catch {
    if (owner.signal.aborted || !port.current()) return;
    error.value = '无法读取最新通知任务，草稿已保留。';
  } finally {
    latestRead = undefined;
    busy.value = false;
  }
}
function cancel(): void {
  if (busy.value || pending.value || !port.drafts.canCancel()) return;
  port.removeDraft('cancel');
  emit('close');
}
</script>

<template>
  <div v-draft="presentation" ref="panel" class="editor">
    <NotificationFields
      v-model="draft"
      :disabled="busy || !!pending"
      :credentials-ready="credentialsReady"
      :secrets="values"
      :configured="configured"
      @secret="editSecret"
    />
    <nexus-toast v-if="error" :tone="pending ? 'warning' : 'danger'" :message.prop="t(error)" />
    <nexus-toast v-else-if="notice" :message.prop="t(notice)" @nexus-close="notice = ''" />
    <nexus-toast v-else-if="session.testResult" :tone="session.testResult.state === 'failed' ? 'danger' : session.testResult.state === 'succeeded' ? 'success' : 'warning'"
      :message.prop="notificationTestMessage(session.testResult, draft.kind)" @nexus-close="session.testResult = undefined" />
    <nexus-toast v-else-if="pending && !busy" tone="warning" :message.prop="observationLabel(observation)" />
  </div>
  <Teleport defer :to="footer">
    <div class="actions">
      <button v-if="session.conflict" :disabled="busy || !!pending" @click="loadLatest">
        {{ t('取消修改并载入最新') }}
      </button>
      <button v-if="error && task && !credentialsReady" :disabled="busy" @click="loadCredentials(task.id)">
        {{ t('重试') }}
      </button>
      <button
        v-if="task"
        :disabled="busy || !!pending || dirty || !port.can('notifications.test')"
        v-help="dirty ? t('先保存当前修改，再测试已保存的任务。') : ''"
        :aria-busy="session.pendingAction === 'test' && (busy || observation === 'checking')"
        @click="commands.test()"
      >
        {{ caption('test', '测试通知') }}
      </button>
      <button :disabled="busy || !!pending" @click="cancel">{{ t('取消') }}</button>
      <button
        class="primary"
        :disabled="
          busy || !!pending || session.conflict || !credentialsReady || !port.can('notifications.write')
        "
        :aria-busy="session.pendingAction === 'save' && (busy || observation === 'checking')"
        @click="save"
      >
        {{ caption('save', '保存') }}
      </button>
    </div>
  </Teleport>
</template>

<style scoped>
.editor {
  display: grid;
  gap: var(--nx-form-group-gap);
  min-width: 0;
}
.editor p {
  margin: 0;
  color: var(--muted);
}
.error {
  color: var(--nx-color-danger) !important;
}
.actions {
  display: flex;
  justify-content: flex-end;
  gap: 12px;
  flex-wrap: wrap;
}
.actions button {
  min-width: 80px;
}
.actions button.primary {
  background: var(--accent-strong);
  color: white;
  border-color: var(--accent-strong);
}
</style>
