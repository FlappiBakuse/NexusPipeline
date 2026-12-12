<script setup lang="ts">
import { computed, nextTick, ref, shallowRef, watch, toRefs } from 'vue';
import type { AutomationStore } from '../app/store';
import ModalTransition from '../components/ModalTransition.vue';
import BindingEditorDialog from './BindingEditorDialog.vue';
import AutomationRows from './AutomationRows.vue';
import AutomationEditorDialog from './AutomationEditorDialog.vue';
import AutomationDeleteDialog from './AutomationDeleteDialog.vue';
import { useScriptTypes, type ScriptChoice } from './script-types';
import { scriptPathKey } from './script-paths';
import type { AutomationDraft } from '../control/automation';
import type { AutomationBundle } from '../control/wire.generated';
import AutomationExchange from './AutomationExchange.vue';
import { automationSession, AutomationCommands, AutomationEditor, type EntityKind, AutomationSave } from './automation-editor';
import { t } from '../app/locale';
import { createIdentity } from '../control/identity';
import type { ControlAutomationReorder } from '../control/wire.generated';
import './automation-messages';
import { loadTemplate, templateKey } from './script-template';
import { useAccountSummaries } from './account-summary';
import { accountDraft, retainBindingCandidate } from './account-draft';
import { observationLabel, usePendingObservation } from './pending-observation';
import { useOutcomeTrends } from './outcome-trends';
const props = defineProps<{ store: AutomationStore; kind: EntityKind; visible: boolean }>();
const summaries = useAccountSummaries(props.store, () => props.visible && props.kind === 'users');
const session = automationSession(props.store, props.kind);
const { saving, error, notice, pending } = toRefs(session);
const editorModel = new AutomationEditor(props.store, () => props.kind, session);
const { activeKind, selected, editing, userGlobal, draftKey, draft, catalog, bundle, createLabel } =
  editorModel;
const trend = useOutcomeTrends(props.store, 'scripts',
  () => props.visible && props.kind === 'scripts' && !!bundle.value?.scripts.length,
  () => catalog.value?.catalogRevision);
watch([editing, selected, userGlobal], () => editorModel.rememberTrayEditor(), { immediate: true });
const instanceId = editorModel.instance;
const isCurrent = () => editorModel.current();
const commands = new AutomationCommands(props.store, session, (action) => {
  if (action.key === draftKey.value && (action.action === 'save' || action.action === 'import'))
    editing.value = false;
  if (action.action === 'remove' && deleting.value?.id === action.target) deleting.value = null;
});
const saveOwner = new AutomationSave(props.store, editorModel, session, commands);
const nativeBinding = ref('');
const bindingEditor = computed(() => {
  if (!nativeBinding.value || !bundle.value) return null;
  const saved = bundle.value.bindings.find(row => row.id === nativeBinding.value);
  const draftAccount = activeKind.value === 'users' && editing.value ? accountDraft(props.store, selected.value) : undefined;
  const binding = saved ?? draftAccount?.items.find(row => row.id === nativeBinding.value);
  const script = bundle.value?.scripts.find(row => row.id === binding?.scriptId);
  const revision = (kind: string, id: string) => catalog.value?.revisions.find(row => row.kind === kind && row.id === id)?.revision ?? 0;
  return binding && script ? {
    bindingId: binding.id, bindingRevision: revision('binding', binding.id),
    scriptRevision: revision('script', script.id), extensionId: script.extensionId,
    draftBinding: saved ? undefined : {
      userId: binding.userId, scriptId: script.id, scriptRevision: revision('script', script.id),
      candidateId: draftAccount?.candidates[binding.id]
    }
  } : null;
});
function bindDraftCandidate(id: string): void {
  if (bindingEditor.value?.draftBinding) {
    retainBindingCandidate(props.store, selected.value, bindingEditor.value.bindingId, id);
    notice.value = t('已保留到草稿，请保存账号。');
  }
}
const deleting = ref<{ id: string; name: string; revision: number } | null>(null);
const observation = usePendingObservation({ key: () => commands.observationKey,
  visible: () => props.visible, allowed: () => commands.canObserve, busy: () => saving.value,
  read: () => commands.check(), event: () => props.store.state.events?.catalogRevision });
const confirming = computed(() => observation.value === 'checking');
const pendingLabel = computed(() => pending.value?.definitionCommitted && !pending.value.catalogReady && confirming.value
  ? t('正在更新页面…') : observationLabel(observation.value));
const sourceAction = computed(() => !!pending.value?.sourcePending && !!pending.value.catalogReady && !pending.value.sourceSelection);
const rowFeedback = computed(() => {
  const action = pending.value;
  if (!action || action.action === 'save' || action.action === 'import' || action.action === 'remove' && deleting.value) return;
  const labels = { move: '正在保存顺序…', avatar: '正在更新头像…', remove: '删除中…' };
  return { id: action.target, action: action.action, label: saving.value ? t(labels[action.action]) : pendingLabel.value };
});
const exchangeOpen = ref(false);
const exchangeMounted = ref(false);
const exchangePending = ref(false);
const importFile = ref<File>();
const typesOpen = ref(false);
const scriptChoice = ref('');
let chosenCard: HTMLElement | undefined;
const { installed: scriptCatalog, choices: scriptChoices, genericOnly, loading: typesLoading, error: typesError } =
  useScriptTypes(props.store, () => props.kind === 'scripts' && props.visible, () => typesOpen.value);
const typesReady = computed(() => typesOpen.value && !genericOnly.value && !typesLoading.value &&
  (!!scriptCatalog.value || !!typesError.value));
watch([typesOpen, genericOnly, () => props.visible], ([open, direct, visible]) => {
  if (!open || !direct || !visible) return;
  editorModel.createScript();
  typesOpen.value = false;
});
const listedRows = computed(() => {
  const values = bundle.value?.[props.kind] || [];
  return [...values].sort((a, b) => Number('order' in a ? a.order : 0) - Number('order' in b ? b.order : 0));
});
const dropPreview = shallowRef<{ id: string; catalog: typeof catalog.value; rows: typeof listedRows.value;
  authority: AbortSignal }>();
const displayedRows = computed(() => {
  const preview = dropPreview.value;
  return preview && saving.value && pending.value?.id === preview.id && catalog.value === preview.catalog &&
    !preview.authority.aborted && isCurrent() && props.store.can('automation.read') ? preview.rows : listedRows.value;
});
const createDisabled = computed(() => !catalog.value || saving.value || !!pending.value || exchangePending.value ||
  !props.store.can('automation.write'));
const emptyText = computed(
  () =>
    ({
      users: ['暂无用户', '添加用户后，可以为每个账号单独绑定脚本。'],
      scripts: ['暂无脚本实例', '创建一个脚本实例后，它会出现在这里并可加入调度队列。'],
      queues: ['暂无调度队列', '把多个脚本串成一个可重复执行的工作流。']
    })[props.kind]
);
function beginCreate(): void {
  activeKind.value = props.kind;
  userGlobal.value = false;
  if (activeKind.value === 'scripts') {
    chosenCard = undefined;
    typesOpen.value = true;
  } else edit();
}
function chooseScript(event: MouseEvent, choice?: ScriptChoice): void {
  editorModel.createScript(choice?.extensionId);
  if (!editing.value) return;
  chosenCard = event.currentTarget as HTMLElement;
  scriptChoice.value = choice?.label ?? t('通用脚本');
  typesOpen.value = false;
}
async function returnToTypes(): Promise<void> {
  typesOpen.value = true;
  editing.value = false;
  await nextTick();
  chosenCard?.focus({ preventScroll: true });
}
function closeEditor(): void {
  typesOpen.value = false;
  editing.value = false;
}
async function importScript(file: File): Promise<void> {
  if (saving.value || pending.value || exchangePending.value) return;
  const id = selected.value,
    key = draftKey.value;
  saving.value = true;
  error.value = '';
  try {
    const imported = await loadTemplate(props.store, file, id);
    if (!isCurrent() || selected.value !== id || draftKey.value !== key) return;
    if (imported.bundle.attachments.length) {
      importFile.value = file;
      exchangeMounted.value = true;
      exchangeOpen.value = true;
      return;
    }
    draft.value = imported.value as AutomationDraft;
    props.store.drafts.set(scriptPathKey(id), imported.paths);
    props.store.drafts.set(templateKey(id), { bundle: imported.bundle });
  } catch (reason) {
    error.value = reason instanceof Error ? reason.message : '导入文件无法解析。';
  } finally {
    saving.value = false;
  }
}
const edit = (row?: unknown) => editorModel.edit(row);
function askRemove(row: { id: string; name: string }): void {
  if (!pending.value && !saving.value && !exchangePending.value)
    deleting.value = { id: row.id, name: row.name, revision: editorModel.revision(row.id) };
}
async function remove(name?: string): Promise<void> {
  const target = deleting.value;
  if (!target || !props.visible || saving.value || pending.value || !props.store.can('automation.delete') ||
      (props.kind === 'users' && name !== target.name)) return;
  activeKind.value = props.kind;
  selected.value = target.id;
  saving.value = true;
  error.value = '';
  const body = props.store.command();
  (body.removed as unknown[]).push({
    kind: activeKind.value.slice(0, -1),
    id: target.id,
    expectedRevision: target.revision
  });
  await commands.commit({ body, target: target.id, kind: activeKind.value,
    id: body.operationId,
    action: 'remove',
    key: 'automation/' + instanceId + '/' + props.kind + '/' + activeKind.value + '/' + target.id,
    name: target.name
  });
}
let reorderedHandle: HTMLElement | undefined;
async function reorder(ids: string[], itemId: string): Promise<void> {
  if (pending.value || saving.value || exchangePending.value || !catalog.value || !props.store.can('automation.write')) return;
  const body: ControlAutomationReorder = {
    format: 'nexus.control.automation-reorder', version: 1, operationId: createIdentity(),
    expectedCatalogRevision: catalog.value.catalogRevision, kind: ({ scripts: 'script', users: 'user', queues: 'queue' } as const)[props.kind], ids
  };
  const handle = document.activeElement;
  const known = new Map(listedRows.value.map(row => [row.id, row] as const));
  if (!known.has(itemId) || ids.length !== known.size || new Set(ids).size !== ids.length || !ids.every(id => known.has(id))) return;
  reorderedHandle = handle instanceof HTMLElement && handle.localName === 'nexus-drag-handle' ? handle : undefined;
  dropPreview.value = { id: body.operationId, catalog: catalog.value, authority: props.store.client.authoritySignal,
    rows: ids.map(id => known.get(id)!) };
  saving.value = true;
  try { await commands.commit({ body, id: body.operationId, action: 'move', kind: props.kind, target: itemId }); }
  finally { dropPreview.value = undefined; }
}
watch([saving, pending], async ([isSaving, action]) => {
  if (isSaving || action || !reorderedHandle) return;
  const handle = reorderedHandle;
  reorderedHandle = undefined;
  await nextTick();
  if (props.visible && document.activeElement === document.body && handle.isConnected) handle.focus({ preventScroll: true });
});
async function saveAvatar(
  user: AutomationBundle['users'][number],
  revision: number,
  catalogRevision: number
): Promise<void> {
  if (saving.value || pending.value || !isCurrent() || !props.store.can('automation.write')) return;
  const body = {
    ...props.store.command(),
    expectedCatalogRevision: catalogRevision,
    users: [{ expectedRevision: revision, value: user }]
  };
  selected.value = user.id;
  saving.value = true;
  await commands.commit({ body, id: body.operationId, action: 'avatar', kind: props.kind, target: user.id });
}
watch(
  () => props.kind,
  (value) => {
    activeKind.value = value;
  }
);
watch(editing, (value) => {
  if (!value) {
    activeKind.value = props.kind;
    scriptChoice.value = '';
  }
});
watch(() => props.visible, visible => { if (!visible) deleting.value = null; });
function openRow(row: unknown, global: boolean): void {
  activeKind.value = props.kind;
  userGlobal.value = global;
  edit(row);
}
</script>
<template>
  <PageActions :visible="visible && !!listedRows.length">
    <button
      class="primary"
      :disabled="createDisabled"
      @click="beginCreate"
    >
      {{ t(createLabel) }}
    </button>
  </PageActions>
  <div class="entity-list-page">
    <template v-if="visible && !editing">
      <nexus-toast v-if="error && !deleting" :tone="pending ? 'warning' : 'danger'" :message.prop="t(error)" />
      <nexus-toast v-else-if="notice" :message.prop="t(notice)" @nexus-close="notice = ''" />
      <p v-else-if="pending && !rowFeedback && !deleting && !saving" role="status">{{ pendingLabel }}</p>
      <nexus-toast v-else-if="!pending && kind === 'users' && summaries.error" tone="danger" :message.prop="t(summaries.error)" />
      <button v-if="sourceAction" type="button" :disabled="saving || !store.can('configuration.edit')"
        :aria-busy="saving || undefined" @click="commands.continueSource()">{{ t(saving ? '保存中…' : '保存所选配置') }}</button>
      <button v-if="exchangePending" type="button" @click="exchangeOpen = true">{{ t('打开导入预览') }}</button>
    </template>
    <section class="entity-list">
      <p class="operation-announcement" role="status">{{ rowFeedback ? rowFeedback.label : '' }}</p>
      <nexus-empty-state
        v-if="!listedRows.length"
        class="automation-empty page-empty"
        :title="t(emptyText[0]!)"
        :description="t(emptyText[1]!)"
      >
        <nexus-icon slot="icon" :name="kind" />
        <button slot="actions" class="primary" :disabled="createDisabled" @click="beginCreate">
          <nexus-icon name="plus" />{{ t(createLabel) }}
        </button>
      </nexus-empty-state>
      <AutomationRows
        v-else-if="bundle"
        :kind="kind"
        :rows="displayedRows"
        :bundle="bundle"
        :script-catalog="scriptCatalog"
        :trend="trend"
        :store="store"
        :visible="visible"
        :locked="saving || !!pending || exchangePending"
        :committing="saving && !!pending"
        :feedback="rowFeedback"
        :summaries="summaries.items"
        :summary-now="summaries.now"
        @edit="openRow($event, false)"
        @global="openRow($event, true)"
        @remove="askRemove"
        @reorder="reorder"
        @avatar="saveAvatar"
        @error="error = $event"
      />
    </section>
    <ModalTransition>
      <AutomationEditorDialog
        v-if="editing || typesReady"
        :store="store"
        :kind="kind"
        :visible="visible && !nativeBinding"
        :choosing="typesReady"
        :script-choice="scriptChoice"
        :script-choices="scriptChoices"
        :types-loading="typesLoading"
        :types-error="typesError"
        :model="editorModel"
        :session="session"
        :confirming="confirming"
        :pending-label="pendingLabel"
        :source-action="sourceAction"
        :exchange-pending="exchangePending"
        :script-type="scriptCatalog?.find(item => item.extensionId === draft.extensionId)"
        @close="closeEditor"
        @choose-script="chooseScript" @back-to-types="returnToTypes"
        @import="importScript"
        @configure="nativeBinding = $event"
        @save-source="commands.continueSource()"
        @edit-source="commands.editSource()"
        @save="!exchangePending && saveOwner.save($event)"
        @show-exchange="exchangeOpen = true"
      />
    </ModalTransition>
    <nexus-modal
      v-if="kind === 'scripts' && exchangeMounted"
      :open.prop="visible && exchangeOpen"
      size="wide"
      :title="t('导入脚本实例')"
      @nexus-close="exchangeOpen = false"
    >
      <AutomationExchange
        :store="store"
        :visible="visible && exchangeOpen"
        :observing="visible"
        :file="importFile"
        @pending-change="exchangePending = $event"
        @applied="
          exchangeOpen = false;
          editing = false;
          notice = '导入已完成，目录已刷新。';
        "
      />
    </nexus-modal>
  </div>
  <ModalTransition>
    <BindingEditorDialog v-if="bindingEditor" :key="bindingEditor.bindingId" v-bind="bindingEditor" :store="store" :visible="visible"
      @close="nativeBinding = ''" @changed="notice = t('已保存')" @draft-candidate="bindDraftCandidate" />
  </ModalTransition>
  <AutomationDeleteDialog :target="deleting" :kind="kind" :visible="visible"
    :saving="saving && pending?.action === 'remove'" :confirming="confirming && pending?.action === 'remove'"
    :pending="pending?.action === 'remove'" :pending-label="pendingLabel" :error="error"
    @confirm="remove" @cancel="deleting = null" />
</template>
<style scoped>
.entity-list-page,
.entity-list {
  display: grid;
  gap: 14px;
}
.error-text {
  color: var(--bad);
}
.operation-announcement { position: absolute; width: 1px; height: 1px; overflow: hidden; clip-path: inset(50%); white-space: nowrap; }
</style>
