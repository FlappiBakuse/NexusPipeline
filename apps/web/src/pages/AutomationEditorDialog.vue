<script setup lang="ts">
import { computed, nextTick, reactive, ref, toRefs, onMounted, onBeforeUnmount, watch, type ComputedRef } from 'vue';
import type { ExtensionState } from '../control/extensions';
import { metadataText } from '../control/extension-metadata';
import type { AutomationStore } from '../app/store';
import type { AutomationDraft } from '../control/automation';
import type { AutomationBundle } from '../control/wire.generated';
import { AutomationEditor, type EntityKind, type AutomationSession } from './automation-editor';
import { newBindingOverrides } from '../control/draft-defaults';
import { createIdentity } from '../control/identity';
import { markInvalidField, validateForm } from '../components/form-validation';
import { invalidHookFields } from './hook-paths';
import BindingDetail from './BindingDetail.vue';
import ScriptTypes from './ScriptTypes.vue';
import type { ScriptChoice } from './script-types';
import ModalStepHeading from '../components/ModalStepHeading.vue';
import ModalStepTransition from '../components/ModalStepTransition.vue';
import { scrollModalStep } from '../components/modal-step-scroll';
import BindingPolicyFields from './BindingPolicyFields.vue';
import QueueFields from './QueueFields.vue';
import AccountFields from './AccountFields.vue';
import AccountNameField from './AccountNameField.vue';
import ScriptFields from './ScriptFields.vue';
import ScriptActions from './ScriptActions.vue';
import ExtensionOutlet from '../extensions/ExtensionOutlet.vue';
import { draftPresentation, draftDirective as vDraft } from '../app/draft-presentation';
import { t, locale } from '../app/locale';
import { providePathPicker } from './editor-path-picker';
const props = defineProps<{
  store: AutomationStore;
  kind: EntityKind;
  visible: boolean;
  model: AutomationEditor;
  session: AutomationSession;
  confirming?: boolean;
  pendingLabel?: string;
  sourceAction?: boolean;
  exchangePending?: boolean;
  scriptType?: ExtensionState;
  choosing: boolean;
  scriptChoice: string;
  scriptChoices: ScriptChoice[];
  typesLoading: boolean;
  typesError: string;
}>();
const emit = defineEmits<{
  close: [];
  backToTypes: [];
  chooseScript: [event: MouseEvent, choice?: ScriptChoice];
  import: [file: File];
  configure: [id: string];
  saveSource: [];
  editSource: [];
  showExchange: [];
  save: [form: HTMLElement | undefined];
}>();
const form = ref<HTMLElement>();
const modal = ref<HTMLElement>();
const scriptSteps = ref<HTMLElement>();
const bindingSteps = ref<HTMLElement>();
const queueFields = ref<InstanceType<typeof QueueFields>>();
const stepHeading = ref<InstanceType<typeof ModalStepHeading>>();
const {
  activeKind,
  selected,
  existing,
  userGlobal,
  draft,
  queueSchedules,
  bundle,
  accountBindings,
  createLabel
} = props.model;
providePathPicker(() => [props.model.instance, activeKind.value, selected.value, userGlobal.value],
  () => props.visible, error => props.store.report(error));
const { saving, error, notice, pending } = toRefs(props.session);
const presentation: ComputedRef<ReturnType<typeof draftPresentation>> = computed(() => draftPresentation(props.store.editors.target(
  props.store.state.capabilities?.instanceId || '', activeKind.value, selected.value).child('host-form'),
  existing.value, (): boolean => props.model.edited || presentation.value.state.changed || !!props.session.pending));
type BindingOverrides = NonNullable<AutomationBundle['users'][number]['bindingOverrides']>;
const defaultBindingOverrides = newBindingOverrides() as BindingOverrides;
const bindingOverrides = computed(() => (draft.value as AutomationBundle['users'][number]).bindingOverrides || defaultBindingOverrides);
const scriptUnavailable = computed(() => props.model.unavailable);
const specializedTitle = computed(() => props.scriptType && activeKind.value === 'scripts' ?
  (existing.value ? t('编辑脚本实例') : t('新建脚本实例')) + ' · ' +
  (props.scriptType.metadata ? metadataText(props.scriptType.metadata, locale.value).displayName :
    props.scriptType.artifactName || props.scriptType.extensionId) : '');

const stepped = computed(() => !!bindingId.value || !!props.scriptChoice);
const title = computed(() => {
  if (bindingId.value) return t('用户管理') + ' · ' + selectedName.value;
  if (props.choosing) return t('新建脚本实例');
  if (props.scriptChoice) return t('新建脚本实例') + ' · ' + props.scriptChoice;
  if (specializedTitle.value) return specializedTitle.value;
  if (!existing.value) return t(createLabel.value);
  return t(activeKind.value === 'users' ? (userGlobal.value ? '全局管理' : '用户管理') :
    activeKind.value === 'queues' ? '编辑调度队列' : activeKind.value === 'scripts' ? '编辑脚本实例' : '脚本绑定');
});
const focusHeading = () => stepHeading.value?.focus();
let chooserScroll = 0;
watch(() => props.choosing, async choosing => {
  if (!props.visible || !props.scriptChoice || !modal.value || !scriptSteps.value) return;
  if (!choosing) chooserScroll = modal.value.scrollTop;
  await scrollModalStep(modal.value, scriptSteps.value, choosing ? chooserScroll : 0);
  if (!choosing) focusHeading();
});

type Binding = AutomationBundle['bindings'][number];
type EditorHistory = { nexusAccountBinding?: { editorId: string; bindingId: string } };
const editorId = createIdentity();
const accountUrl = location.href;
const accountScreen = computed(() => !!bundle.value && activeKind.value === 'users' && existing.value && !userGlobal.value);
const bindingId = ref('');
const visitedBindings = reactive(new Set<string>());
const details = computed(() => accountScreen.value ? accountBindings.value.filter(binding => visitedBindings.has(binding.id)) : []);
const scripts = computed(() => new Map(bundle.value?.scripts.map(script => [script.id, script])));
const savedBindings = computed(() => new Set(bundle.value?.bindings.map(binding => binding.id)));
const selectedBinding = computed(() => details.value.find(binding => binding.id === bindingId.value));
const selectedName = computed(() => scripts.value.get(selectedBinding.value?.scriptId ?? '')?.name);
let parentScroll = 0;
let parentEntry = '';
let focusPending = false;
let returning = false;
let validateDetail = false;

function historicalBinding(state: EditorHistory | null): string {
  const marker = state?.nexusAccountBinding;
  return location.href === accountUrl && marker?.editorId === editorId ? marker.bindingId : '';
}
function changeBinding(id: string): void {
  if (id === bindingId.value) return;
  if (bindingId.value) {
    const focused = document.activeElement;
    const input = focused?.shadowRoot?.activeElement;
    if (focused?.localName === 'nexus-number-input' && form.value?.contains(focused) && input instanceof HTMLInputElement)
      input.dispatchEvent(new Event('change', { bubbles: true }));
  }
  if (id) {
    if (!bindingId.value) parentScroll = modal.value?.scrollTop ?? 0;
    visitedBindings.add(id);
    parentEntry = id;
  }
  bindingId.value = id;
  focusPending = true;
}
function openBinding(id: string, validate: boolean): void {
  if (!props.visible || location.href !== accountUrl || bindingId.value || returning) return;
  history.pushState({ ...history.state, nexusAccountBinding: { editorId, bindingId: id } }, '');
  validateDetail = validate;
  changeBinding(id);
}
function returnToTypes(): void {
  if (!presentation.value.modified) props.model.releasePristine();
  emit('backToTypes');
}
function returnToAccount(): void {
  if (returning) return;
  if (historicalBinding(history.state)) {
    returning = true;
    history.back();
  } else changeBinding('');
}
function restoreHistory(event: PopStateEvent): void {
  returning = false;
  if (!accountScreen.value || !props.model.editing.value || !props.model.current()) return;
  const id = historicalBinding(event.state);
  changeBinding(id && accountBindings.value.some(binding => binding.id === id) ? id : '');
}
function updateBinding(value: Binding): void {
  accountBindings.value = accountBindings.value.map(binding => binding.id === value.id ? value : binding);
}
function markBindingInputs(root: ParentNode | undefined, fields: readonly string[]): void {
  for (const field of fields) {
    const input = root?.querySelector<HTMLElement>('[data-binding-input="' + field + '"]:not([disabled], [inert])');
    if (input) markInvalidField(input);
  }
}
async function submitEditor(): Promise<void> {
  if (bindingId.value) return;
  if (activeKind.value === 'users' && userGlobal.value) {
    const global = form.value?.querySelector('.binding-policy');
    markBindingInputs(global ?? undefined, invalidHookFields(props.store, selected.value));
  }
  if (!validateForm(form.value)) return;
  if (accountScreen.value) {
    const invalid = accountBindings.value.find(binding => bindingErrors(binding).length ||
      form.value?.querySelector('.binding-detail[data-draft-item="' + CSS.escape(binding.id) +
        '"] nexus-number-input[aria-invalid="true"]:not([inert])'));
    if (invalid) {
      openBinding(invalid.id, true);
      return;
    }
  }
  if (queueFields.value && !(await queueFields.value.validate())) return;
  emit('save', form.value);
}
function bindingErrors(binding: Binding): string[] {
  const overrides = bindingOverrides.value;
  const limit = !overrides.general.syncEnabled && binding.maximumSuccessfulRunsPerDay === 0 ? ['limit'] : [];
  return overrides.advanced.syncEnabled ? limit : [...limit, ...invalidHookFields(props.store, binding.id)];
}
watch([bindingId, () => props.visible], async ([id, visible], [previousId]) => {
  if (id !== previousId && visible && modal.value && bindingSteps.value)
    await scrollModalStep(modal.value, bindingSteps.value, id ? 0 : parentScroll);
  // The component root's v-show is applied in Vue's post-render effects.
  await nextTick();
  if (!focusPending || !props.visible || !modal.value || location.href !== accountUrl) return;
  focusPending = false;
  if (bindingId.value) {
    if (validateDetail) {
      validateDetail = false;
      if (selectedBinding.value)
        markBindingInputs(form.value?.querySelector('.binding-detail:not([inert])') ?? undefined,
          bindingErrors(selectedBinding.value));
      if (!validateForm(form.value)) return;
    }
    focusHeading();
  } else {
    form.value?.querySelector<HTMLElement>(`[data-item-id="${CSS.escape(parentEntry)}"] .binding-entry`)
      ?.focus({ preventScroll: true });
  }
});
onMounted(() => window.addEventListener('popstate', restoreHistory));
onBeforeUnmount(() => {
  window.removeEventListener('popstate', restoreHistory);
  if (historicalBinding(history.state) && !returning) history.back();
  if (selected.value && !presentation.value.modified) props.model.releasePristine();
});
</script>
<template>
  <nexus-modal
    ref="modal"
    :open.prop="visible"
    :size="choosing || activeKind === 'users' && !existing ? 'normal' : 'wide'"
    :title="title"
    :locked.prop="!choosing && saving"
    @nexus-close="emit('close')"
  >
    <ModalStepHeading v-if="stepped" ref="stepHeading" slot="title" :title="title" back
      :locked="saving || !!pending || !!exchangePending"
      @back="bindingId ? returnToAccount() : returnToTypes()" />
    <ScriptActions
        slot="header-actions"
        v-if="activeKind === 'scripts' && !choosing"
        :store="store"
        :script="draft as AutomationBundle['scripts'][number]"
        :existing="existing"
        :locked="saving || !!pending || !!exchangePending"
        @import="emit('import', $event)"
        @error="error = $event"
    />
    <div ref="scriptSteps" class="modal-steps">
      <ModalStepTransition :forward="!choosing">
        <ScriptTypes v-if="choosing || scriptChoice" v-show="choosing" :inert="!choosing"
          :choices="scriptChoices" :can-declare="store.can('automation.declare')"
          :loading="typesLoading" :error="typesError" @choose="(event, choice) => emit('chooseScript', event, choice)" />
      </ModalStepTransition>
      <ModalStepTransition :forward="!choosing">
        <div v-if="!choosing" ref="form" v-draft="presentation" class="editor-pane">
          <template v-if="visible">
            <nexus-toast v-if="error" :tone="pending ? 'warning' : 'danger'" :message.prop="t(error)" />
            <nexus-toast v-else-if="notice" :message.prop="t(notice)" @nexus-close="notice = ''" />
            <p v-else-if="pending && !saving" role="status">{{ pendingLabel }}</p>
          </template>
          <form novalidate :id="'automation-editor-' + kind" @submit.prevent="submitEditor">
            <fieldset :disabled="saving || !!pending || exchangePending" :inert="saving || !!pending || exchangePending" class="editor-fields">
              <QueueFields
                v-if="bundle && activeKind === 'queues'"
                ref="queueFields"
                :model-value="draft as AutomationBundle['queues'][number]"
                v-model:schedules="queueSchedules"
                :bundle="bundle"
                :store="store"
                @update:model-value="draft = $event as AutomationDraft"
                @discard-new-item="presentation.discardNewItem($event)"
              />
              <AccountNameField
                v-else-if="activeKind === 'users' && !existing"
                :model-value="String(draft.name ?? '')"
                @update:model-value="draft = { ...draft, name: $event }"
              />
              <template v-else-if="bundle && accountScreen">
                <div ref="bindingSteps" class="modal-steps">
                  <ModalStepTransition :forward="!!bindingId">
                    <AccountFields
                      v-show="!bindingId"
                      :inert="!!bindingId"
                      :model-value="draft as AutomationBundle['users'][number]"
                      :bundle="bundle"
                      :bindings="accountBindings"
                      @update:model-value="draft = $event as AutomationDraft"
                      @update:bindings="accountBindings = $event"
                      @open-binding="openBinding($event, false)"
                    />
                  </ModalStepTransition>
                  <ModalStepTransition v-for="binding in details" :key="binding.id" :forward="!!bindingId" appear>
                    <BindingDetail v-show="bindingId === binding.id" :binding="binding" :store="store"
                      :script="scripts.get(binding.scriptId)" :account="draft as AutomationBundle['users'][number]"
                      :saved="savedBindings.has(binding.id)" :visible="visible" :active="bindingId === binding.id"
                      @update="updateBinding" @configure="emit('configure', $event)" />
                  </ModalStepTransition>
                </div>
              </template>
              <BindingPolicyFields
                v-else-if="bundle && activeKind === 'users'"
                :id="String(draft.id)"
                :store="store"
                global
                :model-value="bindingOverrides"
                @update:model-value="draft = { ...draft, bindingOverrides: $event as BindingOverrides }"
              />
              <ScriptFields
                v-else-if="activeKind === 'scripts'"
                :model-value="draft as AutomationBundle['scripts'][number]"
                :store="store"
                :script-type="scriptType"
                @update:model-value="draft = $event as AutomationDraft"
              />
              <ExtensionOutlet
                v-if="(activeKind !== 'users' || userGlobal) && (activeKind !== 'scripts' || existing)"
                :target="
                  activeKind === 'scripts'
                    ? 'automation.script.editor'
                    : activeKind === 'users'
                      ? 'automation.global.editor'
                      : 'automation.queue.editor'
                "
                :store="store"
                :visible="visible"
                :entity-id="selected"
                :extension-ids="activeKind === 'scripts' ? (draft.kind === 'specialized' ? [String(draft.extensionId)] : []) : undefined"
              />
            </fieldset>
          </form>
        </div>
      </ModalStepTransition>
    </div>
    <div v-if="!choosing && !bindingId" slot="footer" class="editor-actions"
      :class="{ 'account-actions': activeKind === 'users' && existing }">
      <button type="button" :disabled="saving || !!pending || exchangePending" @click="model.discard()">{{ t('取消') }}</button>
      <button v-if="pending?.sourceRejected" type="button" :disabled="saving || !store.can('automation.write')"
        @click="emit('editSource')">{{ t('调整所选配置') }}</button>
      <button v-if="exchangePending" type="button" class="primary" @click="emit('showExchange')">{{ t('打开导入预览') }}</button>
      <button v-else-if="sourceAction" type="button" class="primary" :aria-busy="saving || undefined"
        :disabled="saving || !store.can('configuration.edit')" @click="emit('saveSource')">{{ t(saving ? '保存中…' : '保存所选配置') }}</button>
      <button
        v-else
        class="primary"
        type="submit"
        :form="'automation-editor-' + kind"
        :disabled="saving || !!pending || scriptUnavailable || !store.can('automation.write')"
        :aria-busy="(saving || confirming) || undefined"
      >
        {{ saving ? t('保存中…') : pending ? pendingLabel : t('保存') }}
      </button>
    </div>
  </nexus-modal>
</template>
<style scoped>
.editor-actions {
  display: flex;
  justify-content: flex-end;
  gap: 12px;
  flex-wrap: wrap;
}
.editor-actions button {
  min-width: 80px;
}
.editor-actions button:not(.primary) {
  color: var(--muted);
}
.account-actions .primary {
  order: -1;
}
.editor-fields {
  display: grid;
  gap: var(--nx-form-group-gap);
  border: 0;
  margin: 0;
  padding: 0;
  min-width: 0;
  box-shadow: none;
}
</style>
