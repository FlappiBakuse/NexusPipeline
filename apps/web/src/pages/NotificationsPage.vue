<script setup lang="ts">
import { observationLabel, usePendingObservation } from './pending-observation';
import { createIdentity } from '../control/identity';
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue';
import type { AppStore } from '../app/store';
import { ControlFailure, objectValue } from '../control/client';
import type { ControlNotificationCommand } from '../control/wire.generated';
import NotificationEditor from './NotificationEditor.vue';
import { notificationEditorPort } from './notification-commands';
import ModalTransition from '../components/ModalTransition.vue';
import ModalStepHeading from '../components/ModalStepHeading.vue';
import ModalStepTransition from '../components/ModalStepTransition.vue';
import { scrollModalStep } from '../components/modal-step-scroll';
import { copyDraft } from '../app/editor-drafts';
import { locale, registerMessages, t } from '../app/locale';
import OutcomeTrend from '../components/OutcomeTrend.vue';
import CardRemark from '../components/CardRemark.vue';
import { useOutcomeTrends } from './outcome-trends';
import './notification-messages';
import {
  notificationCatalog,
  type NotificationCatalog,
  type NotificationPageSession,
  type NotificationChannel,
  type NotificationTask
} from './notification-types';

registerMessages({ 飞书: 'Feishu', 企微: 'WeCom' });
const channelLabels: Record<NotificationChannel, string> = {
  smtp: 'SMTP', feishu: '飞书', wecom: '企微', discord: 'Discord', slack: 'Slack', generic: 'Webhook'
};
const enabledLabels = { 'zh-CN': ['停用', '启用'], 'en-US': ['Disabled', 'Enabled'] } as const;

const props = defineProps<{ store: AppStore; visible: boolean }>();
const catalog = ref<NotificationCatalog | null>(null);
const trend = useOutcomeTrends(props.store, 'notifications',
  () => props.visible && !!catalog.value?.tasks.length, () => catalog.value?.revision);
const loading = ref(false);
const loadError = ref('');
const editor = ref(false);
const choosing = ref(false);
const editing = ref<NotificationTask | null>(null);
const editorView = ref<InstanceType<typeof NotificationEditor>>();
const stepHeading = ref<InstanceType<typeof ModalStepHeading>>();
const chooser = ref<HTMLElement>();
let lastChannel = 'SMTP';
const selecting = computed(() => choosing.value && !editor.value);
const editorModal = ref<HTMLElement>();
const channelSteps = ref<HTMLElement>();
let channelScroll = 0;
watch(selecting, selectingChannel => {
  if (!choosing.value || !props.visible || !editorModal.value || !channelSteps.value) return;
  if (!selectingChannel) channelScroll = editorModal.value.scrollTop;
  void scrollModalStep(editorModal.value, channelSteps.value, selectingChannel ? channelScroll : 0);
});
const dialogTitle = computed(() => {
  if (editing.value && editor.value) return t('编辑通知');
  const label = channel.value === 'smtp' ? 'SMTP' : 'Webhook';
  return t('添加通知任务') + (editor.value && choosing.value ? ' · ' + label : '');
});
const channel = ref<NotificationChannel>('smtp');
const deleting = ref<NotificationTask | null>(null);
const instanceId = props.store.state.capabilities!.instanceId;
const editorPort = computed(() =>
  notificationEditorPort(props.store, instanceId, editing.value?.id || 'new/' + channel.value)
);
const sessionKey = 'notification/page/' + instanceId;
const session = reactive(
  props.store.drafts.get(sessionKey) || {
    pending: null,
    busy: false,
    error: '',
    notice: ''
  }
) as unknown as NotificationPageSession;
props.store.drafts.set(sessionKey, session as unknown as Record<string, unknown>);
let restoredEditor = session.editorTarget;
let readOwner: AbortController | undefined;
const isCurrent = (): boolean => props.store.state.capabilities?.instanceId === instanceId;
const publishedRevision = computed(() => {
  const value = props.store.state.events?.notificationCatalogRevision;
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0 ? value : null;
});
const needsRefresh = (): boolean => publishedRevision.value !== null &&
  (catalog.value?.revision ?? -1) < publishedRevision.value;
watch(
  () => session.pending,
  (pending) => {
    if (pending) props.store.dirty.add(sessionKey);
    else props.store.dirty.delete(sessionKey);
  },
  { immediate: true, flush: 'sync' }
);
watch(
  () => props.visible,
  (visible) => {
    if (visible && !editor.value) void load();
    else readOwner?.abort();
    if (!visible) {
      if (editor.value && editorPort.value.readDraft()?.pendingAction === 'test') restoredEditor = session.editorTarget;
      editor.value = false;
      if (!restoredEditor) delete session.editorTarget;
      choosing.value = false;
      deleting.value = null;
    }
  },
  { immediate: true }
);
onMounted(() => window.addEventListener('online', refreshIfNeeded));
onBeforeUnmount(() => {
  window.removeEventListener('online', refreshIfNeeded);
  readOwner?.abort();
});
watch([() => props.store.state.eventStreamId, publishedRevision], ([stream], [previous]) => {
  if (previous && stream !== previous) {
    readOwner?.abort();
    editor.value = false;
    choosing.value = false;
    catalog.value = null;
  }
  refreshIfNeeded();
});
watch(() => props.store.can('notifications.read'), (allowed) => {
  if (!allowed) {
    readOwner?.abort();
    catalog.value = null;
  } else if (props.visible && !editor.value) void load();
});

async function load(): Promise<void> {
  readOwner?.abort();
  if (!props.visible || !isCurrent() || !props.store.can('notifications.read')) return;
  const owner = new AbortController();
  const authority = props.store.client.authoritySignal;
  const signal = AbortSignal.any([owner.signal, authority]);
  readOwner = owner;
  loading.value = true;
  loadError.value = '';
  try {
    for (let attempt = 0; attempt < 2; attempt++) {
      const result = await props.store.client.read('/control/v1/notifications', notificationCatalog, signal);
      signal.throwIfAborted();
      if (!isCurrent() || !props.store.can('notifications.read')) return;
      adoptCatalog(result);
      if (!needsRefresh()) {
        resumeEditor(result);
        return;
      }
    }
    throw new Error('notification_catalog_not_current');
  } catch (reason) {
    if (!owner.signal.aborted && !authority.aborted && isCurrent()) {
      if (reason instanceof ControlFailure && reason.status === 403) catalog.value = null;
      loadError.value = reason instanceof Error ? reason.message : '通知任务加载失败';
    }
  } finally {
    if (readOwner === owner) loading.value = false;
  }
}
function refreshIfNeeded(): void {
  if (props.visible && !editor.value && !session.pending && needsRefresh()) void load();
}
function adoptCatalog(result: NotificationCatalog): void {
  if (!isCurrent() || !props.store.can('notifications.read')) return;
  if (!catalog.value || result.revision >= catalog.value.revision) catalog.value = result;
}
function resumeEditor(result: NotificationCatalog): void {
  const target = restoredEditor;
  restoredEditor = undefined;
  if (!target || editor.value || !props.store.can('notifications.write')) return;
  delete session.editorTarget;
  if (target.id) {
    const task = result.tasks.find(item => item.id === target.id);
    if (task) openEdit(task);
  } else if (result.tasks.length < result.maximumTasks) openNew(target.channel);
}
function closeEditor(result?: NotificationCatalog): void {
  choosing.value = false;
  if (!editor.value) return;
  if (result) adoptCatalog(result);
  editor.value = false;
  delete session.editorTarget;
  if (!result && !session.pending) void load();
  else refreshIfNeeded();
}
function openEditor(): void {
  restoredEditor = undefined;
  readOwner?.abort();
  editor.value = true;
  session.editorTarget = { id: editing.value?.id, channel: channel.value };
}
function openNew(value: NotificationChannel): void {
  lastChannel = value === 'smtp' ? 'SMTP' : 'Webhook';
  channel.value = value;
  editing.value = null;
  openEditor();
}
async function returnToChannels(): Promise<void> {
  editor.value = false;
  delete session.editorTarget;
  refreshIfNeeded();
  await nextTick();
  chooser.value?.querySelector<HTMLElement>(`[aria-label="${lastChannel}"]`)?.focus({ preventScroll: true });
}
watch(() => editor.value && choosing.value, step => { if (step) stepHeading.value?.focus(); }, { flush: 'post' });
function openEdit(task: NotificationTask): void {
  choosing.value = false;
  channel.value = task.kind === 'smtp' ? 'smtp' : task.configuration.webhookKind;
  editing.value = task;
  openEditor();
}
async function command(
  action: 'delete' | 'reorder',
  fields: Partial<ControlNotificationCommand>
): Promise<boolean> {
  const capability = action === 'delete' ? 'notifications.delete' : 'notifications.write';
  if (!isCurrent() || !catalog.value || session.busy || session.pending || !props.store.can(capability))
    return false;
  const body: ControlNotificationCommand = {
    format: 'nexus.control.notification-command',
    version: 1,
    action,
    operationId: createIdentity(),
    expectedCatalogRevision: catalog.value.revision,
    ...fields
  };
  session.pending = copyDraft(body);
  session.busy = true;
  session.error = '';
  session.notice = '';
  try {
    const saved = await props.store.client.write(
      '/control/v1/notifications/' + action,
      body,
      (value) => {
        const result = notificationCatalog(value);
        if (result.revision !== body.expectedCatalogRevision + 1)
          throw new TypeError('notification_result_unbound');
        if (action === 'delete' && result.tasks.some((task) => task.id === body.taskId))
          throw new TypeError('notification_delete_unbound');
        return result;
      },
      body.operationId
    );
    session.pending = null;
    adoptCatalog(saved);
    session.notice = '通知任务已更新。';
    return true;
  } catch (reason) {
    if (!(reason instanceof ControlFailure && reason.uncertain)) {
      session.error = reason instanceof Error ? reason.message : '操作失败';
      session.pending = null;
    }
    return false;
  } finally {
    session.busy = false;
    refreshIfNeeded();
  }
}
async function checkPending(): Promise<void> {
  const body = session.pending;
  if (!isCurrent() || !body || session.busy || !props.store.can('operations.read')) return;
  session.busy = true;
  session.error = session.notice = '';
  try {
    const authority = props.store.client.authoritySignal;
    const current = () => isCurrent() && !authority.aborted && session.pending?.operationId === body.operationId &&
      props.store.can('operations.read') && props.store.can('notifications.read');
    if (session.verifiedId !== body.operationId) {
      const result = await props.store.client.read('/control/v1/operations/' + body.operationId, objectValue, authority);
    const kind = body.action === 'delete' ? 'notification.task.delete' : 'notification.catalog.reorder';
    if (result.operationId !== body.operationId || result.kind !== kind) throw Error('通知操作类型不匹配。');
      if (!current() || result.status !== 'completed') return;
      session.verifiedId = body.operationId;
    }
    const revision = body.expectedCatalogRevision + 1;
    const latest = catalog.value && catalog.value.revision >= revision ? catalog.value :
      await props.store.client.read('/control/v1/notifications', notificationCatalog, authority);
    if (!current() || latest.revision < revision) return;
    if (latest.revision === revision && (body.action === 'delete' ? latest.tasks.some(task => task.id === body.taskId) :
      !body.order || latest.tasks.some((task, i) => task.id !== body.order![i]) || latest.tasks.length !== body.order.length)) return;
    adoptCatalog(latest);
    session.pending = null;
    session.verifiedId = '';
    session.notice = '原通知操作已确认完成。';
  } catch {
    return;
  } finally {
    session.busy = false;
  }
}
const observation = usePendingObservation({
  key: () => session.pending?.operationId || '', visible: () => props.visible && isCurrent(),
  allowed: () => props.store.can('operations.read') && props.store.can('notifications.read'),
  busy: () => session.busy, read: checkPending, event: () => publishedRevision.value
});

async function remove(): Promise<void> {
  const task = deleting.value;
  if (!task) return;
  const saved = await command('delete', { taskId: task.id, expectedTaskRevision: task.revision });
  if (saved || session.pending) deleting.value = null;
}
async function reorder(ids: string[], itemId: string, list: EventTarget | null): Promise<void> {
  const order = new Set(ids);
  if (
    !catalog.value ||
    ids.length !== catalog.value.tasks.length ||
    order.size !== ids.length || !order.has(itemId) ||
    catalog.value.tasks.some(task => !order.has(task.id))
  )
    return;
  if (session.busy || session.pending || catalog.value.tasks.every((task, i) => task.id === ids[i])) return;
  session.movedId = itemId;
  const handle = (list as HTMLElement | null)?.querySelector<HTMLElement>('nexus-drag-handle[item-id="' + CSS.escape(itemId) + '"]:focus-within');
  await command('reorder', { order: ids });
  await nextTick();
  if (props.visible && handle?.isConnected && document.activeElement === document.body) handle.focus({ preventScroll: true });
}
</script>

<template>
  <main class="notifications-page">
    <PageActions :visible="visible">
      <button
        class="primary"
        :disabled="
          session.busy ||
          !!session.pending ||
          !store.can('notifications.write') ||
          (!!catalog && catalog.tasks.length >= catalog.maximumTasks)
        "
        @click="choosing = true"
      >
        {{ t('添加通知任务') }}
      </button>
  </PageActions>
    <template v-if="visible && !editor">
      <nexus-toast v-if="session.error || loadError" :tone="session.pending ? 'warning' : 'danger'" :message.prop="t(session.error || loadError)" />
      <nexus-toast v-else-if="session.notice" :message.prop="t(session.notice)" @nexus-close="session.notice = ''" />
      <nexus-toast v-else-if="session.pending && !session.busy" tone="warning" :message.prop="observationLabel(observation)" />
    </template>
    <nexus-spinner v-if="loading && !catalog" :label="t('通知任务加载中…')" />
    <nexus-sortable-list
      v-else-if="catalog && catalog.tasks.length"
      class="task-list entity-card-grid"
      :aria-label="t('通知任务')"
      :ids.prop="catalog.tasks.map((task) => task.id)"
      :disabled.prop="session.busy || !!session.pending || !store.can('notifications.write')"
      @nexus-reorder="reorder($event.detail.ids, $event.detail.itemId, $event.currentTarget)"
    >
      <article v-for="task in catalog.tasks" :key="task.id" class="task entity-card" :data-item-id="task.id">
        <div class="entity-card-top">
          <nexus-drag-handle
            :item-id="task.id"
            :label="t('拖拽排序')"
            :disabled.prop="session.busy || !!session.pending || !store.can('notifications.write')"
          />
          <span class="avatar entity-card-avatar" aria-hidden="true">{{ task.name.slice(0, 1) }}</span>
          <div class="copy entity-card-copy">
            <h2 class="entity-card-name" :title="task.name">{{ task.name }}</h2>
            <p v-if="session.pending && ((session.pending.action === 'reorder' && session.movedId === task.id) || session.pending.taskId === task.id)" class="entity-card-feedback"
              role="status">{{ observation === 'idle' ? t(session.pending.action === 'reorder' ? '正在保存顺序…' : '删除中…') : observationLabel(observation) }}</p>
            <div class="badges entity-card-meta">
              <nexus-badge :label="t(channelLabels[task.kind === 'smtp' ? 'smtp' : task.configuration.webhookKind])" />
              <nexus-badge
                :label="enabledLabels[locale][task.isEnabled ? 1 : 0]"
                :tone="task.isEnabled ? 'success' : 'neutral'"
              />
            </div>
          </div>
        </div>
        <div class="entity-card-middle"><OutcomeTrend kind="notifications" :series="trend(task.id)" /></div>
        <div class="entity-card-actions">
          <CardRemark :text="task.remark" />
          <div class="entity-card-action-group">
            <nexus-icon-button icon="edit" :label="t('编辑通知')"
              :disabled.prop="session.busy || !!session.pending || !store.can('notifications.write')" @click="openEdit(task)" />
            <nexus-icon-button icon="trash" class="danger-action" :label="t('删除')"
              :disabled.prop="session.busy || !!session.pending || !store.can('notifications.delete')" @click="deleting = task" />
          </div>
        </div>
      </article>
    </nexus-sortable-list>
    <nexus-empty-state
      v-else-if="catalog"
      :title="t('尚未添加通知任务')"
      :description="t('点击右上角“添加通知任务”，配置 SMTP 或 Webhook 发送目标。')"
    />
    <ModalTransition>
      <nexus-modal v-if="choosing || editor && catalog" ref="editorModal" :open.prop="visible" :title="dialogTitle" :size="selecting ? 'normal' : 'wide'"
        :locked.prop="!!editorView?.busy" @nexus-close="closeEditor()">
        <ModalStepHeading v-if="choosing && editor" ref="stepHeading" slot="title" :title="dialogTitle" back
          :locked="!!editorView?.busy || !!editorView?.pending" @back="returnToChannels" />
        <div ref="channelSteps" class="modal-steps">
          <ModalStepTransition :forward="!selecting">
            <div v-if="choosing" v-show="selecting" ref="chooser" :inert="!selecting" class="channel-choices">
              <button type="button" aria-label="SMTP" :disabled="!catalog" @click="openNew('smtp')">
                <strong>SMTP</strong>
                <span>{{ t('通过邮件服务器发送通知。') }}</span>
              </button>
              <button type="button" aria-label="Webhook" :disabled="!catalog" @click="openNew('feishu')">
                <strong>Webhook</strong>
                <span>{{ t('发送到飞书、企业微信、Slack、Discord 或自定义 Webhook。') }}</span>
              </button>
            </div>
          </ModalStepTransition>
          <ModalStepTransition :forward="!selecting">
            <div v-if="editor && catalog" :key="editing?.id || channel">
              <NotificationEditor ref="editorView" footer="#notification-editor-actions"
                :port="editorPort" :task="editing" :tasks="catalog.tasks" :channel="channel" :catalog-revision="catalog.revision"
                :visible="visible" @close="closeEditor()" @saved="closeEditor" />
            </div>
          </ModalStepTransition>
        </div>
        <div v-if="editor && catalog" id="notification-editor-actions" slot="footer" />
      </nexus-modal>
    </ModalTransition>
    <ModalTransition>
      <nexus-confirm-dialog
        v-if="deleting"
        :open.prop="visible"
        :title="t('删除通知任务')"
        :message="t('删除「{name}」会清除其发送凭据。引用它的配置将无法再通过该任务发送通知。').replace('{name}', () => deleting!.name)"
        tone="danger"
        :busy.prop="session.busy" :confirm-label.prop.camel="session.busy ? t('删除中…') : t('确认')"
        @nexus-confirm="remove"
        @nexus-cancel="deleting = null"
        @nexus-close="deleting = null"
      />
    </ModalTransition>
  </main>
</template>

<style scoped>
.notifications-page {
  display: grid;
  gap: 16px;
  min-width: 0;
}
</style>
