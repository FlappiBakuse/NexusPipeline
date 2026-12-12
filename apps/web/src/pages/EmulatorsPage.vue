<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, shallowRef, watch } from 'vue';
import type { AutomationStore } from '../app/store';
import { errorMessage, locale, registerMessages, t } from '../app/locale';
import { validateForm } from '../components/form-validation';
import CardRemark from '../components/CardRemark.vue';
import ModalTransition from '../components/ModalTransition.vue';
import { ControlFailure } from '../control/client';
import { discoverEmulators, emulatorKey, type EmulatorInventory, type EmulatorVendor } from '../control/emulators';
import { createIdentity } from '../control/identity';
import type { ControlAutomationChange, ControlAutomationReorder, EmulatorCatalogGroup, EmulatorCatalogInstance } from '../control/wire.generated';
import EmulatorRegistrationForm from './EmulatorRegistrationForm.vue';
import { emulatorObservations, emulatorScope, instancePresentation, publishEmulatorInventory,
  summarizeEmulatorScan, type EmulatorScanOutcome, vendorName } from './emulator-presentation';

registerMessages({ 空闲: 'Idle', 未登记: 'Unregistered' });

const props = defineProps<{ store: AutomationStore; visible: boolean }>();
const store = props.store;
const snapshot = computed(() => store.state.automation);
const groups = computed(() => [...(snapshot.value?.bundle.emulatorGroups ?? [])].sort((a, b) => a.order - b.order));
const instances = computed(() => {
  const byGroup = new Map<string, EmulatorCatalogInstance[]>();
  for (const item of snapshot.value?.bundle.emulatorInstances ?? []) {
    const group = byGroup.get(item.groupId);
    if (group) group.push(item);
    else byGroup.set(item.groupId, [item]);
  }
  for (const group of byGroup.values()) group.sort((a, b) => a.order - b.order);
  return byGroup;
});
const registered = computed(() => new Set((snapshot.value?.bundle.emulatorInstances ?? []).map(item =>
  emulatorKey(item.identification))));
const scope = computed(() => emulatorScope(store));
const observations = emulatorObservations(store);
const inventory = shallowRef<EmulatorInventory>();
const lastScan = shallowRef<EmulatorScanOutcome>();
const diagnostics = computed(() => inventory.value?.filter(group => group.diagnostics.length) ?? []);
const editing = ref<{ id: string; revision: number; displayName: string; remark: string }>();
const editedGroup = computed(() => groups.value.find(group => group.id === editing.value?.id));
const mode = ref<'choose' | 'register' | 'edit'>();
const deleting = ref<{ kind: 'emulatorGroup' | 'emulatorInstance'; id: string; name: string; revision: number }>();
const notice = ref('');
const error = ref('');
const emptyDiscovery = ref(false);
const scanning = ref(false);
const busy = ref(false);
const canRead = computed(() => store.can('automation.read'));
const canWrite = computed(() => canRead.value && store.can('automation.write'));
const canRegister = computed(() => canWrite.value && store.can('automation.declare'));
const canDelete = computed(() => canWrite.value && store.can('automation.delete'));
let discoveryOwner: AbortController | undefined;
let modalEpoch = 0;

function revision(kind: 'emulatorGroup' | 'emulatorInstance', id: string): number {
  return snapshot.value?.revisions.find(item => item.kind === kind && item.id === id)?.revision ?? 0;
}
function abortDiscovery(): void {
  discoveryOwner?.abort();
  discoveryOwner = undefined;
  scanning.value = false;
}
function show(next?: typeof mode.value): void {
  abortDiscovery();
  modalEpoch++;
  error.value = '';
  emptyDiscovery.value = false;
  lastScan.value = undefined;
  mode.value = next;
}
function close(): void {
  editing.value = undefined;
  deleting.value = undefined;
  show();
}
watch([() => props.visible, scope, canRead], ([visible, current, allowed], previous) => {
  close();
  if (current !== previous[1] || !allowed) {
    inventory.value = undefined;
    notice.value = '';
  }
  if (visible && allowed && groups.value.some(({ vendor }) => vendor !== 'adb')) void scan('status');
}, { immediate: true, flush: 'sync' });
onBeforeUnmount(close);

function present(instance: EmulatorCatalogInstance) {
  const observed = observations.value.scope === scope.value
    ? observations.value.items.get(emulatorKey(instance.identification)) : undefined;
  return instancePresentation(instance, observed?.identification.generation === instance.identification.generation ? observed : undefined);
}
const groupCards = computed(() => groups.value.map(group => {
  const entries = (instances.value.get(group.id) ?? []).map(item => ({ ...item, ...present(item) }));
  const running = entries.filter(item => item.status === 'online').length;
  const idle = entries.every(item => item.status === 'stopped');
  const statusLabel = running ? t('{n} 运行中').replace('{n}', String(running))
    : t(!entries.length ? '未登记' : idle ? '空闲' : '未检测');
  return { group, count: entries.length, running, statusLabel,
    shown: entries.slice(0, entries.length > 4 ? 3 : 4), overflow: Math.max(0, entries.length > 4 ? entries.length - 3 : 0) };
}));
const instanceCount = (n: number) => t('{n} 个实例').replace('{n}', String(n));
function failure(reason: unknown): string {
  if (reason instanceof ControlFailure && reason.status === 409 && reason.code === 'emulator_in_use') {
    const references = reason.referencingScripts ?? [];
    const visible = references.slice(0, 5);
    const names = new Intl.ListFormat(locale.value).format(visible.map(script => script.name));
    const omitted = (reason.totalCount ?? references.length) - visible.length;
    if (names && omitted > 0)
      return t('模拟器仍被以下脚本及其他 {count} 个脚本引用：{scripts}')
        .replace('{count}', () => new Intl.NumberFormat(locale.value).format(omitted)).replace('{scripts}', () => names);
    return names
      ? t('模拟器仍被以下脚本引用：{scripts}').replace('{scripts}', () => names)
      : t('模拟器仍被脚本引用，请先修改脚本的模拟器实例。');
  }
  return errorMessage(reason instanceof Error ? reason.message : 'request_failed');
}
async function write(body: ControlAutomationChange | ControlAutomationReorder, success?: () => void): Promise<boolean> {
  if (!props.visible || !canWrite.value || busy.value || !snapshot.value) return false;
  const epoch = modalEpoch, currentScope = scope.value, authority = store.client.authoritySignal;
  const current = () => props.visible && scope.value === currentScope && epoch === modalEpoch && !authority.aborted;
  busy.value = true;
  error.value = '';
  notice.value = '';
  try {
    await store.writeCatalog(body, authority);
    await store.refreshCatalog(body.expectedCatalogRevision + 1, authority);
    if (current()) success?.();
    return true;
  } catch (reason) {
    if (current()) error.value = failure(reason);
    return false;
  } finally {
    busy.value = false;
  }
}
async function scan(action: 'merge' | 'select' | 'status', vendor?: EmulatorVendor): Promise<void> {
  if (!snapshot.value || !canRead.value || !props.visible || busy.value) return;
  if (discoveryOwner && scanning.value) return;
  if (action === 'merge' && !canRegister.value) return;
  abortDiscovery();
  const owner = new AbortController();
  discoveryOwner = owner;
  const signal = AbortSignal.any([owner.signal, store.client.authoritySignal]);
  const expected = snapshot.value.catalogRevision, currentScope = scope.value;
  const current = () => !signal.aborted && scope.value === currentScope && discoveryOwner === owner && props.visible;
  scanning.value = action !== 'status';
  if (scanning.value) {
    emptyDiscovery.value = false;
    error.value = '';
  }
  try {
    const result = await discoverEmulators(store.client, expected, signal);
    if (!current()) return;
    inventory.value = result;
    publishEmulatorInventory(store, currentScope, result);
    if (action === 'select' && vendor) lastScan.value = {
      ...summarizeEmulatorScan(vendor, result, registered.value), at: new Date().toISOString()
    };
    if (action !== 'merge') return;
    const discovered = result.flatMap(group => {
      const vendor = group.vendor;
      return vendor === 'adb' ? [] : group.instances.map(({ displayName, identification }) => ({ vendor, displayName, identification }));
    });
    if (!discovered.length) {
      emptyDiscovery.value = true;
      return;
    }
    if (snapshot.value?.catalogRevision !== expected) throw new Error('revision_conflict');
    await write({ ...store.command(), expectedCatalogRevision: expected, mergeEmulators: discovered }, () => {
      close();
      notice.value = diagnostics.value.length ? '模拟器已登记，部分厂商有发现诊断。' : '已登记发现的模拟器。';
    });
  } catch (reason) {
    if (!current()) return;
    if (action === 'select' && vendor) lastScan.value = {
      ...summarizeEmulatorScan(vendor, [], registered.value), at: new Date().toISOString(),
      failed: true, diagnostics: [reason instanceof Error ? reason.message : 'request_failed']
    };
    if (action === 'merge') error.value = failure(reason);
  } finally {
    if (discoveryOwner === owner) {
      discoveryOwner = undefined;
      scanning.value = false;
    }
  }
}
function openEdit(group: EmulatorCatalogGroup): void {
  editing.value = { id: group.id, displayName: group.displayName, remark: group.remark, revision: revision('emulatorGroup', group.id) };
  show('edit');
}
function saveGroup(event: SubmitEvent): void {
  const draft = editing.value, group = editedGroup.value;
  if (busy.value || !canWrite.value || !draft || !group || !validateForm(event.currentTarget as HTMLFormElement)) return;
  const displayName = draft.displayName.trim(), remark = draft.remark.trim();
  if (displayName === group.displayName && remark === group.remark) { close(); return; }
  void write({ ...store.command(), emulatorGroups: [{ expectedRevision: draft.revision, value: { ...group, displayName, remark } }] }, close);
}
function register(value: {
  vendor: EmulatorCatalogGroup['vendor']; displayName: string; remark: string; identification: EmulatorCatalogInstance['identification'];
}): void {
  if (!canRegister.value || groupMissing() || registered.value.has(emulatorKey(value.identification))) return;
  const { vendor, displayName, remark, identification } = value;
  const existing = editedGroup.value ?? (vendor === 'adb' ? undefined : groups.value.find(group => group.vendor === vendor));
  const nextOrder = (items: readonly { order: number }[]) => Math.max(-1, ...items.map(item => item.order)) + 1;
  const group = existing ?? { id: createIdentity(), vendor, displayName, remark, order: nextOrder(groups.value) };
  const instance = { id: createIdentity(), groupId: group.id, displayName, remark, identification,
    order: nextOrder(instances.value.get(group.id) ?? []) };
  void write({ ...store.command(),
    emulatorGroups: existing ? [] : [{ expectedRevision: 0, value: group }],
    emulatorInstances: [{ expectedRevision: 0, value: instance }]
  }, () => {
    if (editing.value) show('edit');
    else close();
    notice.value = '模拟器已登记。';
  });
}
function groupMissing(): boolean {
  return !!editing.value && !editedGroup.value;
}
function askDelete(kind: 'emulatorGroup' | 'emulatorInstance', id: string, name: string): void {
  error.value = '';
  deleting.value = { kind, id, name, revision: revision(kind, id) };
}
function cancelDelete(): void {
  deleting.value = undefined;
  error.value = '';
}
function remove(): void {
  const target = deleting.value;
  if (!target || !canDelete.value) return;
  void write({ ...store.command(), removed: [{ kind: target.kind, id: target.id, expectedRevision: target.revision }] }, cancelDelete);
}
async function reorder(event: CustomEvent<{ ids: readonly string[]; itemId: string }>, groupId?: string): Promise<void> {
  if (!snapshot.value || !canWrite.value || busy.value) return;
  const { ids, itemId } = event.detail;
  const before = groupId ? instances.value.get(groupId) ?? [] : groups.value;
  const keys = new Set(ids);
  if (keys.size !== ids.length || keys.size !== before.length || !keys.has(itemId) ||
      before.some(item => !keys.has(item.id)) || before.every((item, index) => item.id === ids[index])) return;
  const list = event.currentTarget as HTMLElement;
  const handle = list.querySelector<HTMLElement>('nexus-drag-handle[item-id="' + CSS.escape(itemId) + '"]:focus-within');
  await write({
    format: 'nexus.control.automation-reorder', version: 1, operationId: createIdentity(),
    expectedCatalogRevision: snapshot.value.catalogRevision, ids,
    ...(groupId ? { kind: 'emulatorInstance', groupId } : { kind: 'emulatorGroup' })
  });
  await nextTick();
  if (props.visible && handle?.isConnected && document.activeElement === document.body) handle.focus({ preventScroll: true });
}
</script>

<template>
  <div class="emulators-page" v-if="visible">
    <PageActions :visible="visible && !!groups.length">
      <button type="button" class="primary" :disabled="!canRegister || !snapshot || busy" @click="show('choose')">
        {{ t('添加模拟器') }}
      </button>
    </PageActions>
    <nexus-toast v-if="error && !mode && !deleting" tone="danger" :message.prop="error" />
    <nexus-toast v-if="notice && !mode && !deleting" :tone="notice === '模拟器已登记，部分厂商有发现诊断。' ? 'warning' : 'success'"
      :message.prop="t(notice)" @nexus-close="notice = ''" />
    <nexus-sortable-list v-if="groups.length" class="entity-card-grid"
      :aria-label="t('模拟器管理')" :ids.prop="groups.map(group => group.id)" :disabled.prop="busy || !canWrite"
      @nexus-reorder="reorder($event)">
      <article v-for="{ group, count, running, statusLabel, shown, overflow } in groupCards" :key="group.id" class="entity-card" :data-item-id="group.id">
        <div class="entity-card-top">
          <nexus-drag-handle :item-id="group.id" :label="t('拖动或使用方向键排序')" :disabled.prop="busy || !canWrite" />
          <span class="entity-card-avatar" aria-hidden="true">{{ vendorName(group.vendor).slice(0, 1) }}</span>
          <div class="entity-card-copy">
            <h2 class="entity-card-name" :title="group.displayName">{{ group.displayName }}</h2>
            <div class="entity-card-meta">
              <nexus-badge :label="group.vendor === 'adb' ? 'ADB' : vendorName(group.vendor)" tone="info" />
              <nexus-badge :label="statusLabel" :tone="running ? 'success' : 'neutral'" />
            </div>
          </div>
        </div>
        <div class="entity-card-middle" :class="{ 'empty-well': !count }">
          <template v-if="!count">
            <span class="entity-card-empty-icon" aria-hidden="true">
              <svg width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-linecap="round">
                <rect x="4" y="1.5" width="8" height="13" rx="1.5" /><path d="M7 12h2" />
              </svg>
            </span>
            <div class="entity-card-empty-copy">
              <strong>{{ t('暂未登记多开实例') }}</strong><span>{{ t('点击编辑扫描本机或添加多开') }}</span>
            </div>
          </template>
          <div v-else :class="count === 1 ? 'emu-single' : count === 2 ? 'emu-pair' : 'emu-grid'">
            <div v-for="item in shown" :key="item.id" class="emu-chip" :title="`${item.displayName} · ${item.endpoint || item.port} · ${item.label}`">
              <div class="emu-chip-main">
                <span class="status-dot" :class="{ success: item.status === 'online' }" aria-hidden="true" />
                <div class="emu-chip-copy">
                  <strong class="emu-chip-name">{{ item.displayName }}</strong>
                  <small v-if="count === 1" class="emu-chip-port">{{ item.endpoint || item.port }}</small>
                </div>
              </div>
              <nexus-badge v-if="count === 1" :label="item.label" :tone="item.status === 'online' ? 'success' : 'neutral'" />
              <div v-else-if="count === 2" class="emu-chip-details">
                <span class="emu-chip-port">{{ item.endpoint || item.port }}</span>
                <span class="emu-chip-status">{{ item.label }}</span>
              </div>
              <span v-else class="emu-chip-port">{{ item.portNumber ?? '—' }}</span>
            </div>
            <div v-if="overflow" class="emu-chip overflow-chip">+{{ instanceCount(overflow) }}</div>
          </div>
        </div>
        <div class="entity-card-actions">
          <CardRemark :text="group.remark" />
          <div class="entity-card-action-group">
            <nexus-icon-button icon="edit" :label="t('编辑模拟器')" :disabled.prop="busy || !canWrite" @click="openEdit(group)" />
            <nexus-icon-button icon="trash" class="danger-action" :label="t('删除模拟器')" :disabled.prop="busy || !canDelete"
              @click="askDelete('emulatorGroup', group.id, group.displayName)" />
          </div>
        </div>
      </article>
    </nexus-sortable-list>
    <nexus-empty-state v-else-if="snapshot && canRead" class="page-empty" :title="t('暂未添加模拟器')"
      :description="t('点击“添加模拟器”扫描本机或手动登记 ADB 连接。')">
      <nexus-icon slot="icon" name="emulators" />
      <button slot="actions" type="button" class="primary" :disabled="!canRegister || busy" @click="show('choose')">
        <nexus-icon name="plus" />{{ t('添加模拟器') }}
      </button>
    </nexus-empty-state>
    <ul v-if="diagnostics.length && !mode" class="discovery-diagnostics">
      <li v-for="group in diagnostics" :key="group.vendor">
        {{ vendorName(group.vendor) }} · {{ group.diagnostics.map(errorMessage).join(' · ') }}
      </li>
    </ul>

    <ModalTransition>
      <nexus-modal v-if="mode" :open.prop="visible"
        :size="mode === 'choose' ? 'normal' : 'wide'"
        :title="t(mode === 'choose' ? '添加模拟器' : mode === 'edit' ? '编辑模拟器' : editing ? '添加实例' : '手动添加模拟器')"
        @nexus-close="close">
        <div v-if="mode === 'choose'" class="channel-choices choice-cards">
          <button type="button" :disabled="scanning || busy || !canRegister" :aria-busy="scanning" @click="scan('merge')">
            <strong>{{ t('自动发现模拟器') }}</strong>
            <nexus-spinner v-if="scanning" :label="t('正在发现模拟器…')" />
            <span v-else>{{ t('扫描本机的 MuMu、雷电和 BlueStacks。') }}</span>
          </button>
          <button type="button" :disabled="!canRegister" @click="show('register')">
            <strong>{{ t('手动添加模拟器') }}</strong>
            <span>{{ t('选择厂商实例或填写通用 ADB 连接。') }}</span>
          </button>
        </div>
        <EmulatorRegistrationForm v-else-if="mode === 'register' && !groupMissing()"
          form-id="emulator-register" :group="editedGroup" :busy="busy" :scanning="scanning"
          :inventory="inventory" :registered="registered" :last-scan="lastScan"
          @scan="scan('select', $event)" @vendor-change="lastScan = undefined" @register="register" />
        <template v-else-if="editing && editedGroup">
          <form id="emulator-edit" class="edit-fields" novalidate @submit.prevent="saveGroup">
            <div class="edit-grid">
              <label><span>{{ t('模拟器名称') }} <em aria-hidden="true">*</em></span><input v-model="editing.displayName" required maxlength="512" :disabled="busy" /></label>
              <label>{{ t('厂商') }} <input :value="vendorName(editedGroup.vendor)" readonly /></label>
            </div>
            <label>{{ t('备注') }} <textarea v-model="editing.remark" rows="2" maxlength="4000" :disabled="busy" /></label>
          </form>
          <div class="instance-header">
            <h3>{{ t('已登记的实例') }} <nexus-badge :label="String(instances.get(editedGroup.id)?.length ?? 0)" /></h3>
            <button type="button" :disabled="busy || !canRegister" @click="show('register')">{{ t('添加实例') }}</button>
          </div>
          <nexus-sortable-list v-if="instances.get(editedGroup.id)?.length" class="registered-instance-list"
            :aria-label="t('已登记的实例')" :disabled.prop="busy || !canWrite"
            :ids.prop="(instances.get(editedGroup.id) ?? []).map(item => item.id)" @nexus-reorder="reorder($event, editedGroup.id)">
            <div v-for="item in instances.get(editedGroup.id)" :key="item.id" :data-item-id="item.id" class="registered-instance">
              <nexus-drag-handle :item-id="item.id" :label="t('拖动或使用方向键排序')" :disabled.prop="busy || !canWrite" />
              <span class="status-dot" :class="{ success: present(item).status === 'online' }" aria-hidden="true" />
              <span>{{ item.displayName }} <small>{{ present(item).port }} · {{ present(item).label }}</small></span>
              <nexus-icon-button icon="trash" class="danger-action" :label="t('移除实例')" :disabled.prop="busy || !canDelete"
                @click="askDelete('emulatorInstance', item.id, item.displayName)" />
            </div>
          </nexus-sortable-list>
          <p v-else class="registered-instance-list empty-instance-list">{{ t('暂未登记实例') }}</p>
        </template>
        <p v-if="emptyDiscovery" role="status">{{ t('未发现可登记的模拟器。你可以手动添加 ADB 连接。') }}</p>
        <ul v-if="diagnostics.length && mode === 'choose'" class="discovery-diagnostics">
          <li v-for="group in diagnostics" :key="group.vendor">
            {{ vendorName(group.vendor) }} · {{ group.diagnostics.map(errorMessage).join(' · ') }}
          </li>
        </ul>
        <nexus-toast v-if="error && !deleting" tone="danger" :message.prop="error" />
        <div v-if="mode !== 'choose'" slot="footer" class="dialog-actions">
          <button type="button" @click="mode === 'register' && editing ? show('edit') : close()">{{ t('取消') }}</button>
          <button type="submit" class="primary" :disabled="busy || (mode === 'register' ? !canRegister || groupMissing() : !canWrite)"
            :form="mode === 'register' ? 'emulator-register' : 'emulator-edit'">{{ t('保存') }}</button>
        </div>
      </nexus-modal>
    </ModalTransition>
    <ModalTransition>
      <nexus-confirm-dialog v-if="deleting" :open.prop="visible" tone="danger" :busy.prop="busy"
        :title="t(deleting.kind === 'emulatorGroup' ? '删除模拟器' : '移除实例')"
        :message="error || t(deleting.kind === 'emulatorGroup' ? '删除「{name}」及其登记实例？' : '从模拟器管理中移除「{name}」？')
          .replace('{name}', () => deleting!.name) + ' ' + t('此操作仅移除枢链中的登记。')"
        :confirm-disabled.prop.camel="!!error"
        @nexus-confirm="remove" @nexus-cancel="cancelDelete" @nexus-close="cancelDelete" />
    </ModalTransition>
  </div>
</template>

<style scoped>
.emulators-page, .edit-fields, .edit-fields label { display: grid; gap: 12px; min-width: 0; }
.edit-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 16px; }
.edit-fields label { gap: var(--nx-form-label-gap); color: var(--muted); font-size: 12px; font-weight: 600; }
.edit-fields em { color: var(--bad); font-style: normal; }
.registered-instance, .instance-header, .dialog-actions { display: flex; align-items: center; gap: 8px; }
.dialog-actions { justify-content: flex-end; gap: var(--nx-action-gap); flex-wrap: wrap; }
.dialog-actions > button { min-width: 80px; }
.instance-header { justify-content: space-between; margin-block: 18px 10px; padding-top: 18px; border-top: 1px solid var(--border); }
.instance-header h3 { display: flex; align-items: center; gap: 8px; margin: 0; font-size: 15px; }
.registered-instance-list { display: block; border: 1px solid var(--border); border-radius: var(--nx-radius-md); }
.empty-instance-list { margin: 0; padding: 10px 12px; color: var(--muted); }
.registered-instance { padding: 6px 10px; }
.registered-instance + .registered-instance { border-top: 1px solid var(--border); }
.registered-instance > span:not(.status-dot) { flex: 1; min-width: 0; overflow-wrap: anywhere; }
.registered-instance small { display: block; color: var(--muted); }
.registered-instance nexus-icon-button { --size: 34px; flex: none; --nx-color-text: var(--bad); }
.emu-single { display: grid; min-width: 0; }
.emu-pair { display: grid; grid-template-columns: minmax(0, 1fr); grid-template-rows: repeat(2, 34px); gap: 8px; height: 76px; }
.emu-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); grid-template-rows: repeat(2, 34px); gap: 8px; height: 76px; }
.emu-chip {
  display: flex; align-items: center; justify-content: space-between; gap: 6px;
  min-width: 0; min-height: 32px; padding: 0 10px;
  border: 1px solid var(--border); border-radius: var(--nx-radius-sm); background: var(--content-control); font-size: 12px;
}
.emu-single .emu-chip { padding: 8px 11px; gap: 10px; }
.emu-chip-main { display: flex; align-items: center; gap: 7px; min-width: 0; }
.emu-single .emu-chip-main { gap: 9px; }
.emu-chip-copy { min-width: 0; }
.emu-chip-name { display: block; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-weight: 600; }
.emu-chip-port { color: var(--muted); font-size: 11px; font-variant-numeric: tabular-nums; }
.emu-pair .emu-chip { gap: 8px; }
.emu-pair .emu-chip-name {
  display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 2;
  overflow-wrap: anywhere; white-space: normal; line-height: 14px;
}
.emu-chip-details { display: grid; flex-shrink: 0; min-width: 0; max-width: 52%; text-align: end; line-height: 13px; }
.emu-chip-details > span { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.emu-chip-status { color: var(--muted); font-size: 10px; }
.status-dot { flex: none; width: 7px; height: 7px; border-radius: 50%; background: var(--muted); }
.status-dot.success { background: var(--ok); box-shadow: 0 0 0 3px var(--ok-soft); }
.overflow-chip { justify-content: center; color: var(--muted); font-weight: 600; }
.discovery-diagnostics { color: var(--muted); padding-inline-start: 20px; overflow-wrap: anywhere; }
@media (max-width: 600px) {
  .edit-grid { grid-template-columns: minmax(0, 1fr); gap: 12px; }
}
@media (max-width: 600px) or (pointer: coarse) {
  .entity-card-grid > .entity-card { row-gap: 8px; padding-block-end: 10px; }
  .registered-instance nexus-icon-button { --size: 44px; }
}
</style>
