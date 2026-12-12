<script setup lang="ts">
import { computed, inject, nextTick, onMounted, onUnmounted, ref, watch } from 'vue';
import type { MenuItem } from '@nexuspipeline/extension-sdk';
import type { AppStore } from '../app/store';
import { confirmAction } from './plugin-operations';
import { locale, registerMessages, t } from '../app/locale';
import { usePluginBrowser, canUninstall, compatiblePlugin, pluginBadges, pluginRowId, type PluginRow } from './plugin-catalog';
import { localPluginsKey } from './local-plugins';
import { observationLabel, usePendingObservation } from './pending-observation';
import { PluginOperations } from './plugin-operations';
import { usePluginHistory } from './plugin-history';
import PluginDetails from '../components/PluginDetails.vue';
import PluginFilters from '../components/PluginFilters.vue';
import './plugin-messages';

const props = defineProps<{ store: AppStore; visible: boolean }>();
const local = inject(localPluginsKey)!;
const scanPending = ref(true);
const initialScanDone = ref(false);
const upgrading = ref(false);
const installing = computed(() => props.store.state.events?.initialExtensions === 'installing');
const startupReady = computed(() => props.store.state.events !== null && !installing.value);
const readsVisible = () => props.visible && startupReady.value && initialScanDone.value && !upgrading.value;
const localRevision = () => local.revision.value;
const browser = usePluginBrowser(props.store, readsVisible, local.items, localRevision),
  owner = new PluginOperations(props.store);
const {
  view,
  selected,
  selectedId,
  filtered,
  search,
  kind,
  order,
  descending,
  busy,
  error,
  details,
  detailLoading,
  detailError,
  catalog
} = browser;
registerMessages({
  更多插件操作: 'More plugin actions',
  尚未安装插件: 'No plugins installed',
  '在插件仓库中查找游戏适配和扩展功能。': 'Explore game integrations and extensions in the plugin store.',
  浏览插件仓库: 'Browse plugin store',
  仓库暂无插件: 'No plugins in the store'
});
const emptyCatalog = computed(() => startupReady.value && !scanPending.value && !busy.value &&
  !browser.rows.value.length && !error.value && !local.error.value);
const session = owner.state;
const confirming = ref(false);
const locked = computed(() => !startupReady.value || scanPending.value || upgrading.value || busy.value || session.busy || !!session.pending);
const canManage = computed(() => props.store.can('extensions.write'));
const canScan = computed(() => local.available.value && canManage.value);
const hasFooterActions = computed(() => view.value === 'store' || canScan.value);
const canEnable = computed(() => canScan.value && props.store.can('settings.write'));
const listColumn = ref<HTMLElement | null>(null);
const detailColumn = ref<HTMLElement | null>(null);
const descriptionTarget = ref<HTMLElement | null>(null);
const mobileDetail = ref(false);
const { history, historyNext, historyBusy, loadHistory } = usePluginHistory(
  props.store,
  readsVisible,
  () => session.pending,
  localRevision
);
const narrowScreen = matchMedia('(max-width: 719px)');
const narrow = ref(narrowScreen.matches);
const inDetail = computed(() => narrow.value && mobileDetail.value && !!selected.value && !emptyCatalog.value);
function syncLayout(): void {
  narrow.value = narrowScreen.matches;
}
const actionAnchor = ref<HTMLElement>();
const menuOpen = ref(false);
const secondary = computed<MenuItem[]>(() => {
  const row = selected.value;
  if (!row) return [];
  if (row.local) return row.local.canReject && canEnable.value ? [{
    id: 'reject', label: t('拒绝本地插件'), disabled: locked.value || local.busy.value, tone: 'danger'
  }] : [];
  const disabled = locked.value || !canManage.value;
  const actions: MenuItem[] = [];
  if (view.value === 'installed') actions.push({
    id: 'setting', label: t(activeButton('setting') ? '正在应用…' : row.installed?.desiredEnabled ? '禁用插件' : '启用插件'),
    disabled: disabled || !props.store.can('settings.write'), tone: 'neutral'
  });
  if (canUninstall(row)) actions.push({
    id: 'remove', label: t(activeButton('remove') ? '正在卸载…' : '卸载插件'),
    disabled, tone: 'danger', separatorBefore: !!actions.length
  });
  return inDetail.value ? actions : actions.reverse();
});
function runSecondary(id: string): void {
  menuOpen.value = false;
  const row = selected.value;
  if (!row || !secondary.value.some(item => item.id === id && !item.disabled)) return;
  if (id === 'setting') void enable(row);
  if (id === 'remove') void apply(row, 'remove');
  if (id === 'reject') void enableLocal(row, true);
}
watch([inDetail, selectedId, locked, () => props.visible], () => { menuOpen.value = false; });
onUnmounted(() => narrowScreen.removeEventListener('change', syncLayout));
onMounted(() => {
  narrowScreen.addEventListener('change', syncLayout);
  descriptionTarget.value = document.getElementById('page-description-override');
});
const compatible = (row: PluginRow) =>
  compatiblePlugin(row, props.store.state.capabilities?.hostVersion || '0.0.0');
const badges = (row: PluginRow) => pluginBadges(row, session.pending?.extensionId === row.extensionId, compatible(row));
async function apply(row: PluginRow, action: 'install' | 'upgrade' | 'remove'): Promise<void> {
  if (locked.value || !canManage.value || (action === 'remove' ? !canUninstall(row) : !row.candidate || !compatible(row)))
    return;
  if (action === 'remove' && !(await confirmAction(t('卸载此插件？运行中的资源将由宿主协调。'), undefined, {}))) return;
  await owner.apply(
    action === 'remove' ? row.installed! : row.candidate!,
    action,
    row.installation,
    catalog.value
  );
  if (props.visible && !session.pending) await browser.load(false);
}
async function enable(row: PluginRow): Promise<void> {
  if (locked.value || !row.installed) return;
  const directory = await owner.enable(row.installed);
  if (directory) await browser.adoptDirectory(directory);
  else if (props.visible) await browser.load(false);
}
async function enableLocal(row: PluginRow, reject = false): Promise<void> {
  const item = row.local;
  if (!item || (reject ? !item.canReject : item.state !== 'pendingApproval' && item.state !== 'pendingUpdate') ||
    locked.value || confirming.value || !canEnable.value) return;
  const update = item.state === 'pendingUpdate';
  const authority = props.store.client.authoritySignal;
  const risk = t(item.kind === 'managed-code'
    ? '发布者未经官方验证。插件代码会在宿主进程中运行，并使用宿主进程的操作系统权限。请确认信任此文件后继续。'
    : '发布者未经官方验证。请核对专项插件申报的能力和适用范围，并确认信任此文件后继续。');
  const context = item.kind === 'data-specialized'
    ? '\n\n' + t('适用项目') + ' · ' + (item.gameName || t('未提供')) + '\n' +
      t('申报能力') + ' · ' + (item.capabilities.join(' · ') || t('未申报'))
    : '';
  confirming.value = true;
  try {
    const message = reject ? t('从模拟本地目录移除此候选插件？') :
      update ? t('将使用此本地发行包更新插件，并保留当前启用设置。') : risk + context;
    if (!(await confirmAction(`${row.name} · v${row.version}\n\n${message}\n\n${item.relativePath}`,
      authority, { title: t(reject ? '拒绝本地插件' : update ? '更新本地官方插件？' : '启用非官方插件？'),
        confirmLabel: t(reject ? '拒绝本地插件' : update ? '更新插件' : '确认启用') })) ||
      !props.visible || authority.aborted || !canEnable.value) return;
    const candidate = local.items.value.find(value => value.candidateId === item.candidateId);
    if (!candidate || candidate.state !== item.state) {
      session.errorExtensionId = item.extensionId;
      session.error = 'extension_local_candidate_changed';
    } else await owner.enableLocal(candidate, reject);
  } finally {
    confirming.value = false;
  }
  if (session.error === 'extension_local_candidate_changed' || (!session.pending && !session.error)) {
    await scanLocal(false);
    if (!local.error.value) return;
  }
  await local.refresh();
  if (props.visible && !session.pending) await browser.load(false);
}
async function inspect(retry: boolean): Promise<void> {
  const localOperation = session.pending?.kind === 'local';
  const directory = await (retry ? owner.retry() : owner.inspect());
  if (localOperation && !session.pending) await local.refresh();
  if (directory) await browser.adoptDirectory(directory);
  else if (props.visible && !session.pending) await browser.load(false);
}
const observation = usePendingObservation({
  key: () => {
    const command = session.pending;
    return command?.local?.operationId || command?.apply?.operationId || command?.setting?.operationId || '';
  },
  visible: () => props.visible && !session.retryable, allowed: () => props.store.can('operations.read'),
  busy: () => session.busy || upgrading.value, read: () => inspect(false),
  event: () => props.store.state.events?.extensionGeneration
});
function activeButton(action: string): boolean {
  const command = session.pending;
  return !!command && command.extensionId === selected.value?.extensionId &&
    !session.retryable && (session.busy || observation.value === 'checking') &&
    (command.apply?.command.action === action || command.kind === action || action === 'setting' && command.kind === 'reconcile');
}
const updates = computed(() => browser.rows.value.filter((row) => row.update && compatible(row)));
async function updateAll(): Promise<void> {
  const source = catalog.value;
  if (locked.value || !canManage.value || !source) return;
  const items = updates.value;
  upgrading.value = true;
  try {
    await owner.upgradeAll(items.map(row => ({ candidate: row.candidate!, installed: row.installed! })), source,
      () => props.visible && catalog.value?.identity.sha256 === source.identity.sha256 && items.every(compatible));
  } finally {
    upgrading.value = false;
  }
}
const selectedHistory = computed(() => history.value.filter((item) => item.extensionId === selected.value?.extensionId));
let localWork: Promise<void> | undefined;
function scanLocal(onEntry: boolean): Promise<void> {
  if (localWork) return localWork;
  if (!startupReady.value) return Promise.resolve();
  scanPending.value = true;
  localWork = (async () => {
    // Let the page readers release their prepared reads before scan invalidates them.
    await nextTick();
    if (onEntry && !local.available.value) await local.refresh();
    if (startupReady.value && (!onEntry || props.visible) && canScan.value) await local.scan();
  })().finally(() => {
    localWork = undefined;
    scanPending.value = false;
    initialScanDone.value = true;
  });
  return localWork;
}
watch([() => props.visible, startupReady], ([visible, ready]) => {
  if (visible && ready) void scanLocal(true);
}, { immediate: true, flush: 'sync' });
watch(view, () => {
  mobileDetail.value = false;
});
async function select(id: string): Promise<void> {
  mobileDetail.value = true;
  void browser.select(id);
  if (narrow.value) {
    await nextTick();
    detailColumn.value?.querySelector<HTMLElement>('h3')?.focus();
  }
}
async function backToList(): Promise<void> {
  mobileDetail.value = false;
  await nextTick();
  listColumn.value?.querySelector<HTMLElement>('[aria-pressed="true"]')?.focus();
}
</script>
<template>
  <PageActions :visible="visible" :back-label="inDetail ? t('返回插件列表') : undefined" @back="backToList">
    <button v-if="!inDetail" type="button"
      class="plugin-tab"
      :class="{ primary: view === 'installed' }"
      :aria-pressed="view === 'installed'"
      @click="view = 'installed'"
    >
      {{ t('本地插件') }}
    </button>
    <button v-if="!inDetail" type="button"
      class="plugin-tab"
      :class="{ primary: view === 'store' }"
      :aria-pressed="view === 'store'"
      @click="view = 'store'"
    >
      {{ t('插件仓库') }}
    </button>
    <button v-if="session.pending && session.retryable" :disabled="session.busy || !canManage" :aria-busy="session.busy" @click="inspect(true)">{{ t('重试应用') }}</button>
  </PageActions>
  <Teleport :to="descriptionTarget || 'body'" :disabled="!descriptionTarget">
    <span v-if="visible && view === 'store'">{{ t('浏览官方插件并管理安装版本。') }}</span>
  </Teleport>
  <template v-if="visible">
    <nexus-toast v-if="session.error && !session.errorExtensionId" :tone="session.pending ? 'warning' : 'danger'" :message.prop="t(session.error)" />
    <nexus-toast v-else-if="session.notice" :message.prop="t(session.notice)" @nexus-close="session.notice = ''" />
    <nexus-toast v-else-if="session.pending && !session.busy" tone="warning" :message.prop="observationLabel(observation)" />
    <nexus-toast v-else-if="!session.pending && error" tone="danger" :message.prop="t(error)" />
    <nexus-toast v-if="local.error.value" tone="danger" :message.prop="t(local.error.value)" @nexus-close="local.error.value = ''" />
  </template>
  <nexus-empty-state v-if="emptyCatalog" class="page-empty"
    :title="t(view === 'store' ? '仓库暂无插件' : '尚未安装插件')"
    :description="view === 'installed' ? t('在插件仓库中查找游戏适配和扩展功能。') : ''">
    <nexus-icon slot="icon" name="plugins" />
    <button v-if="view === 'installed'" slot="actions" class="primary" @click="view = 'store'">{{ t('浏览插件仓库') }} ↗</button>
    <button v-if="view === 'installed' && canScan" slot="actions" :disabled="locked || local.busy.value"
      @click="scanLocal(false)">{{ t('扫描本地目录') }}</button>
    <button v-if="view === 'store'" slot="actions" :disabled="locked || !canManage"
      @click="browser.load(true)">{{ t('刷新仓库') }}</button>
  </nexus-empty-state>
  <div v-else class="plugin-workspace" :class="{ store: view === 'store', detail: inDetail, 'footer-actions': hasFooterActions }">
    <div ref="listColumn" class="plugin-list-column">
      <div v-if="browser.rows.value.length" class="plugin-search">
        <nexus-text-input
          :value.prop="search"
          :placeholder="t('搜索插件名称、标签或游戏')"
          :aria-label="t('搜索插件名称、标签或游戏')"
          @nexus-change="search = $event.detail.value"
        />
        <PluginFilters
          :kind="kind"
          :order="order"
          :descending="descending"
          :visible="visible"
          @kind="kind = $event"
          @order="order = $event"
          @descending="descending = $event"
        />
      </div>
      <nexus-scroll-area
        class="plugin-list"
        :label="t(view === 'installed' ? '本地插件' : '插件仓库')"
        :aria-label="t(view === 'installed' ? '本地插件' : '插件仓库')"
        :aria-busy="!startupReady || scanPending || busy || (view === 'installed' && local.busy.value)"
      >
        <div class="plugin-list-items">
          <nexus-loading-state
            v-if="(!startupReady || scanPending || busy) && !browser.rows.value.length"
            :progress.prop="null"
            :label="t(installing ? '正在安装随附插件…' : '正在加载插件…')"
          />
          <nexus-empty-state
            v-else-if="!filtered.length"
            :title="t('没有匹配的插件')"
            :description="t('调整搜索或筛选条件后重试。')"
          />
          <button
            v-for="row in filtered"
            :key="pluginRowId(row)"
            type="button"
            class="plugin-row"
            :class="{ selected: selectedId === pluginRowId(row) }"
            :aria-pressed="selectedId === pluginRowId(row)"
            @click="select(pluginRowId(row))"
          >
            <strong>{{ row.name }}</strong>
            <span class="row-summary">{{ row.summary || row.extensionId }}</span>
            <span class="badges">
              <nexus-badge v-for="badge in badges(row)" :key="badge.label" :tone="badge.tone" :label="t(badge.label)" />
            </span>
          </button>
        </div>
      </nexus-scroll-area>
    </div>
    <div ref="detailColumn" class="plugin-detail-column">
      <PluginDetails
        v-if="selected"
        :key="view + '/' + pluginRowId(selected)"
        :row="selected"
        :details="details"
        :loading="detailLoading"
        :error="detailError"
        :badges="badges(selected)"
        :action-error="session.errorExtensionId === selected.extensionId ? session.error : ''"
        :has-history="selectedHistory.length > 0"
      >
        <template #actions>
          <template v-if="!inDetail">
            <button v-for="item in secondary" :key="item.id" type="button"
              :disabled="item.disabled" :aria-busy="activeButton(item.id)" @click="runSecondary(item.id)">
              {{ item.label }}
            </button>
          </template>
          <template v-if="selected.local">
            <button v-if="(selected.local.state === 'pendingApproval' || selected.local.state === 'pendingUpdate') && canEnable"
              class="primary" type="button" :disabled="locked || local.busy.value" :aria-busy="activeButton('local')" @click="enableLocal(selected)">
              {{ t(activeButton('local') ? '正在应用…' : selected.local.state === 'pendingUpdate' ? '更新插件' : '启用插件') }}
            </button>
          </template>
          <button v-else-if="view === 'store' && (!selected.installed || selected.update)" class="primary" type="button"
            :disabled="locked || !canManage || !compatible(selected)"
            :aria-busy="activeButton(selected.installed ? 'upgrade' : 'install')" @click="apply(selected, selected.installed ? 'upgrade' : 'install')">
            {{ t(activeButton('upgrade') ? '正在更新…' : activeButton('install') ? '正在安装…' : selected.installed ? '更新插件' : '安装插件') }}
          </button>
          <template v-if="inDetail && secondary.length">
            <nexus-icon-button ref="actionAnchor" class="plugin-more" :label="t('更多插件操作')"
              :expanded.prop="menuOpen" :disabled.prop="locked" @click="menuOpen = !menuOpen">
              <svg slot="icon" width="22" height="22" viewBox="0 0 24 24" aria-hidden="true" fill="currentColor">
                <circle cx="5" cy="12" r="1.8" /><circle cx="12" cy="12" r="1.8" /><circle cx="19" cy="12" r="1.8" />
              </svg>
            </nexus-icon-button>
            <Teleport to="body">
              <nexus-menu :anchor.prop="actionAnchor || null" :open.prop="menuOpen" :items.prop="secondary"
                @nexus-close="menuOpen = false" @nexus-action="runSecondary($event.detail.actionId)" />
            </Teleport>
          </template>
        </template>
        <template #history>
          <nexus-spinner v-if="historyBusy && !selectedHistory.length" :label="t('正在读取更新记录…')" />
          <ol v-else-if="selectedHistory.length" class="plugin-history">
            <li v-for="item in selectedHistory" :key="String(item.operationId)">
              <time>{{ new Date(String(item.createdAt)).toLocaleString(locale) }}</time>
              <span>{{ item.action ? t(String(item.action)) + ' · ' : '' }}{{ t(String(item.outcome)) }}</span>
            </li>
          </ol>
          <p v-else class="empty-history">{{ t('暂无更新记录') }}</p>
          <button v-if="historyNext !== null" :disabled="historyBusy" @click="loadHistory(false)">
            {{ t('读取更多记录') }}
          </button>
        </template>
      </PluginDetails>
      <div v-else class="plugin-placeholder">
        <nexus-empty-state :title="t('选择一个插件')" :description="t('从左侧列表选择插件查看完整信息。')">
          <nexus-icon slot="icon" name="plugins" />
        </nexus-empty-state>
      </div>
      <footer v-if="hasFooterActions && !inDetail" class="plugin-footer">
        <small v-if="view === 'store'">{{ t('目录更新时间') }}：{{ catalog?.publishedAt || t('未提供') }}</small>
        <div>
          <template v-if="view === 'store'">
            <button class="primary" :disabled="locked || !canManage || !updates.length" :aria-busy="upgrading" @click="updateAll">
              {{ t('更新所有插件') }}
            </button>
            <button type="button" :disabled="locked || !canManage" :aria-busy="busy" @click="browser.load(true)">
              {{ t('刷新仓库') }}
            </button>
          </template>
          <button v-else type="button" :disabled="locked || local.busy.value"
            :aria-busy="scanPending || local.busy.value" @click="scanLocal(false)">
            {{ t('扫描本地目录') }}
          </button>
        </div>
      </footer>
    </div>
  </div>
</template>
<style scoped>
.plugin-workspace {
  display: grid;
  flex: 1;
  grid-template-columns: minmax(280px, 0.5625fr) minmax(0, 1fr);
  grid-template-rows: minmax(0, 1fr);
  gap: var(--workspace-card-gap);
  align-items: stretch;
  min-height: 0;
}
.plugin-list-column,
.plugin-detail-column {
  min-width: 0;
  min-height: 0;
  display: flex;
  flex-direction: column;
}
.plugin-list-column {
  gap: 12px;
}
.plugin-detail-column {
  gap: 12px;
}
.plugin-search {
  display: flex;
  gap: 8px;
  align-items: start;
}
.plugin-search > nexus-text-input {
  flex: 1;
  width: 0;
  min-width: 0;
}
.plugin-list {
  flex: 1;
  min-height: 0;
  padding: 8px;
  overflow: hidden;
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-lg);
  background: var(--content-card);
  box-shadow: var(--nx-surface-shadow);
}
.plugin-list-items {
  display: flex;
  flex-direction: column;
}
.plugin-row {
  flex: none;
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 4px;
  width: 100%;
  min-height: 86px;
  padding: 10px 12px;
  border: 0;
  border-radius: 0;
  background: transparent;
  box-shadow: none;
  text-align: left;
  line-height: 1.5;
}
.plugin-row + .plugin-row { border-block-start: 1px solid var(--border); }
.plugin-row:hover {
  background: var(--content-control-hover);
}
.plugin-row.selected {
  border-radius: var(--nx-radius-compact);
  background: var(--selected-fill);
  box-shadow: inset 3px 0 var(--accent);
}
.plugin-row > strong {
  font-size: 14px;
  font-weight: 700;
  overflow: hidden;
  white-space: nowrap;
  text-overflow: ellipsis;
}
.row-summary {
  color: var(--muted);
  font-size: 12px;
  font-weight: 500;
  overflow: hidden;
  white-space: nowrap;
  text-overflow: ellipsis;
}
.badges {
  display: flex;
  gap: 8px;
  flex-wrap: wrap;
  align-items: center;
  margin-top: 2px;
}
.plugin-details {
  flex: 1;
}
.plugin-list-items > nexus-empty-state,
.plugin-placeholder > nexus-empty-state {
  border: 0;
  background: transparent;
  box-shadow: none;
}
.plugin-placeholder {
  flex: 1;
  min-height: 0;
  overflow: auto;
  padding: 28px;
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-lg);
  background: var(--content-card);
  box-shadow: var(--nx-surface-shadow);
}
.plugin-footer {
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 12px;
  flex: none;
}
.plugin-footer > small {
  color: var(--muted);
  font-size: 12px;
  min-width: 0;
  overflow-wrap: anywhere;
}
.plugin-footer > div {
  display: flex;
  justify-content: flex-end;
  flex: none;
  gap: 8px;
  margin-inline-start: auto;
}
.plugin-tab {
  min-width: 84px !important;
}
.plugin-more { --size: 44px; }
.plugin-outcome {
  display: flex;
  align-items: center;
  gap: 10px;
  flex-wrap: wrap;
  padding: 10px 0;
}
.plugin-error {
  color: var(--bad);
}
.plugin-notice {
  color: var(--ok);
}
.plugin-error,
.plugin-notice {
  margin: 0 0 12px;
  font-size: 12px;
}
.plugin-history {
  margin: 0;
  padding: 0;
  list-style: none;
  font-size: 12px;
}
.plugin-history > li {
  display: flex;
  flex-wrap: wrap;
  gap: 8px 16px;
  padding: 8px 0;
  border-bottom: 1px solid var(--border);
}
.plugin-history time,
.empty-history {
  color: var(--muted);
  font-size: 12px;
}
.empty-history {
  margin: 0;
}
@media (max-width: 719px) {
  .plugin-workspace {
    grid-template-columns: minmax(0, 1fr);
  }
  .plugin-detail-column {
    display: none;
  }
  .plugin-workspace.detail .plugin-list-column {
    display: none;
  }
  .plugin-workspace.detail .plugin-detail-column {
    display: flex;
  }
  .plugin-workspace.footer-actions:not(.detail) {
    grid-template-rows: minmax(0, 1fr) auto;
  }
  .plugin-workspace.footer-actions:not(.detail) .plugin-detail-column {
    display: contents;
  }
  .plugin-workspace.footer-actions:not(.detail) .plugin-detail-column > :not(.plugin-footer) {
    display: none;
  }
  .plugin-list { padding: 12px; }
  .plugin-row { padding: 14px 16px; gap: 6px; }
  .plugin-search, .plugin-footer > div { gap: var(--nx-action-gap); }
  .plugin-footer {
    flex-wrap: wrap;
  }
}
@media (max-width: 600px) {
  .plugin-tab {
    min-height: 44px;
  }
}
</style>
