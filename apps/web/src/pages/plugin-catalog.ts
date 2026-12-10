import { computed, onBeforeUnmount, reactive, ref, watch, type Ref } from 'vue';
import type { AppStore } from '../app/store';
import { locale } from '../app/locale';
import { metadataText, type ExtensionMetadata } from '../control/extension-metadata';
import { extensionCatalog, extensionDetails, extensionList, newerPluginVersion, releaseSummary, upgradeAvailable, type CatalogEntry, type ExtensionCatalog, type ExtensionDetails, type ExtensionDirectory, type ExtensionState, type LocalExtensionCandidate } from '../control/extensions';
import { pinyin } from 'pinyin-pro';

export interface PluginRow {
  extensionId: string;
  name: string;
  summary: string;
  kind: string;
  version: string;
  installed?: ExtensionState;
  installation?: ExtensionState;
  candidate?: CatalogEntry;
  local?: LocalExtensionCandidate;
  details?: ExtensionDetails;
  update: boolean;
  metadata?: ExtensionMetadata;
  artifactName?: string;
}

export const pluginRowId = (row: PluginRow): string => row.local ? 'local/' + row.local.candidateId : row.extensionId;
export const canUninstall = (row: PluginRow): boolean => !!row.installed && !row.installed.isDevelopmentManaged;
export const incompatibleManifest = 'extension_manifest_incompatible';

export interface PluginBadge {
  label: string;
  tone: 'neutral' | 'info' | 'success' | 'warning' | 'danger';
}

function pluginStatus(row: PluginRow, pending: boolean, compatible: boolean): PluginBadge {
  const reason = row.local?.reason ?? row.installed?.unavailableReason;
  if (reason === 'extension_files_changed' || reason === 'extension_directory_unavailable')
    return { label: '已损坏', tone: 'danger' };
  if (reason === incompatibleManifest) return { label: '不兼容', tone: 'danger' };
  if (reason === 'extension_host_version_unsupported' || !compatible)
    return { label: '需更新宿主', tone: 'warning' };
  if (reason === 'extension_local_source_unverified') return { label: '来源待核验', tone: 'warning' };
  if (row.local?.state === 'unavailable' ||
      (!row.local && reason && reason !== 'debug_simulation_readonly' && reason !== 'extension_files_removed'))
    return { label: '不可用', tone: 'warning' };
  if (pending) return { label: '待应用', tone: 'warning' };
  if (reason === 'extension_files_removed') return { label: '等待移除', tone: 'warning' };
  if (row.local?.state === 'pendingApproval') return { label: '待启用', tone: 'warning' };
  if (row.local?.state === 'awaitingVerification') return { label: '等待官方校验', tone: 'warning' };
  if (row.update || row.local?.state === 'pendingUpdate') return { label: '有更新', tone: 'info' };
  if (row.installed?.activationId || (reason === 'debug_simulation_readonly' && row.installed?.desiredEnabled))
    return { label: '启用中', tone: 'success' };
  if (row.installed?.desiredEnabled) return { label: '待应用', tone: 'warning' };
  return { label: row.installed ? '已停用' : '未安装', tone: 'neutral' };
}

export function pluginBadges(row: PluginRow, pending: boolean, compatible: boolean): PluginBadge[] {
  const badges: PluginBadge[] = [
    row.kind === 'data-specialized' ? { label: '专项插件', tone: 'info' } :
      { label: row.kind === 'managed-code' ? '通用插件' : '类型未知', tone: 'neutral' },
    pluginStatus(row, pending, compatible)
  ];
  if (row.installed?.isUnofficial || row.local?.state === 'pendingApproval')
    badges.push({ label: '非官方', tone: 'warning' });
  return badges;
}

export function usePluginBrowser(store: AppStore, visible: () => boolean, local: Ref<LocalExtensionCandidate[]>, revision: () => number) {
  const installed = ref<ExtensionState[]>([]),
    catalog = ref<ExtensionCatalog | null>(null);
  const localDetails = reactive(new Map<string, ExtensionDetails>());
  const catalogDetails = reactive(new Map<string, ExtensionDetails>());
  const view = ref<'installed' | 'store'>('installed'),
    selectedId = ref('');
  const search = ref(''),
    kind = ref('all'),
    order = ref('name'),
    descending = ref(false);
  const states = { installed: { search: '', kind: 'all', order: 'name', descending: false },
    store: { search: '', kind: 'all', order: 'updated', descending: true } };
  let indexes = new Map<string, { stamp: string; value: PluginIndex }>();
  const busy = ref(false),
    detailLoading = ref(false),
    error = ref(''),
    detailError = ref('');
  const instance = store.state.capabilities!.instanceId;
  const current = () => store.state.capabilities?.instanceId === instance;
  const channel = computed(() => store.state.settings?.saved.values.updates.pluginSource || 'stable');
  let owner: AbortController | undefined, detailOwner: AbortController | undefined;
  let directoryRevision = 0, hasReleaseTrust = false;
  const rows = computed<PluginRow[]>(() => {
    const ids =
      view.value === 'installed'
        ? installed.value.filter((item) => item.isInstalled).map((item) => item.extensionId)
        : catalog.value?.entries.map((item) => item.extensionId) || [];
    const known = ids.map((extensionId) => {
      const installation = installed.value.find((item) => item.extensionId === extensionId);
      const state = installation?.isInstalled ? installation : undefined;
      const candidate = catalog.value?.entries.find((item) => item.extensionId === extensionId);
      const cached = localDetails.get(extensionId);
      const installedDetails = cached?.installedRevision === state?.installedRevision ? cached : undefined;
      const details =
        view.value === 'store'
          ? catalogDetails.get(extensionId) || installedDetails
          : installedDetails;
      const metadata = view.value === 'store' ? candidate?.metadata : state?.metadata;
      const text = metadata && metadataText(metadata, locale.value);
      return {
        extensionId,
        name: text?.displayName || details?.manifest?.displayName || state?.artifactName || candidate?.artifactName || extensionId,
        summary: text?.summary || releaseSummary(details, locale.value),
        kind: state?.kind || details?.manifest?.kind || candidate?.kind || '',
        version: view.value === 'installed' ? state?.packageVersion || details?.packageVersion || '' : candidate?.packageVersion || '',
        metadata, artifactName: state?.artifactName || candidate?.artifactName,
        installed: state,
        installation,
        candidate,
        details,
        update: !!state && !state.isDevelopmentManaged && (installedDetails?.installedRevision === state.installedRevision
          ? upgradeAvailable(installedDetails, candidate, channel.value)
          : newerPluginVersion(state.packageVersion, candidate))
      };
    });
    if (view.value === 'store') return known;
    return [...local.value.map((item) => ({
      extensionId: item.extensionId, name: item.name, summary: item.summary, kind: item.packageVersion ? item.kind : '',
      version: item.packageVersion, artifactName: item.relativePath, local: item, update: false
    })), ...known];
  });
  const searchIndexes = computed(() => {
    const next = new Map<string, { stamp: string; value: PluginIndex }>();
    for (const row of rows.value) {
      const stamp = JSON.stringify([row.metadata || [row.name, row.summary], row.artifactName, row.extensionId]);
      const id = pluginRowId(row);
      const prior = indexes.get(id);
      next.set(id, prior?.stamp === stamp ? prior : { stamp, value: pluginIndex(row) });
    }
    indexes = next; return next;
  });
  const filtered = computed(() => {
    return rows.value
      .filter(row => (kind.value === 'all' || row.kind === kind.value) && matchesPlugin(searchIndexes.value.get(pluginRowId(row))!.value, search.value))
      .sort((left, right) => Number(right.local?.state === 'pendingApproval') - Number(left.local?.state === 'pendingApproval') ||
        comparePlugins(left, right, order.value, descending.value));
  });
  const selected = computed(() => rows.value.find(item => pluginRowId(item) === selectedId.value));
  const details = computed(() =>
    view.value === 'store' ? catalogDetails.get(selectedId.value) : localDetails.get(selectedId.value)
  );
  async function readLocal(state: ExtensionState, signal: AbortSignal): Promise<void> {
    const cached = localDetails.get(state.extensionId);
    if (cached?.installedRevision === state.installedRevision) return;
    const value = await store.client.read(
      '/control/v1/extensions/' + encodeURIComponent(state.extensionId) + '/details',
      (item) => extensionDetails(item, state.extensionId),
      signal
    );
    signal.throwIfAborted();
    if (value.installedRevision !== state.installedRevision)
      throw new TypeError('extension_details_revision_changed');
    if (current() && installed.value.some(item => item.isInstalled && item.extensionId === state.extensionId &&
        item.installedRevision === state.installedRevision)) localDetails.set(state.extensionId, value);
  }
  async function select(extensionId: string): Promise<void> {
    selectedId.value = extensionId;
    detailOwner?.abort();
    detailError.value = '';
    if (selected.value?.local) {
      detailLoading.value = false;
      return;
    }
    if (!visible() || !current()) return;
    const controller = new AbortController();
    detailOwner = controller;
    detailLoading.value = true;
    try {
      if (view.value === 'installed') {
        const state = installed.value.find((item) => item.extensionId === extensionId);
        if (state) await readLocal(state, controller.signal);
      } else {
        const cached = catalog.value;
        if (!cached || catalogDetails.has(extensionId)) return;
        const identity = cached.identity;
        const query = new URLSearchParams({
          generationId: identity.generationId,
          sequence: String(identity.sequence),
          sha256: identity.sha256
        });
        const value = await store.client.read(
          '/control/v1/extensions/catalog/' +
            channel.value +
            '/entries/' +
            encodeURIComponent(extensionId) +
            '/details?' +
            query,
          (item) => extensionDetails(item, extensionId),
          controller.signal
        );
        controller.signal.throwIfAborted();
        if (current() && catalog.value === cached) catalogDetails.set(extensionId, value);
      }
    } catch (reason) {
      if (!controller.signal.aborted && current())
        detailError.value = reason instanceof Error ? reason.message : '发行文档暂不可用';
    } finally {
      if (detailOwner === controller) detailLoading.value = false;
    }
  }
  async function load(refresh: boolean, directory?: ExtensionDirectory): Promise<void> {
    if (!visible() || !current() || (refresh && !store.can('extensions.write'))) return;
    owner?.abort();
    const controller = new AbortController();
    owner = controller;
    busy.value = true;
    error.value = '';
    try {
      const revision = directoryRevision;
      const list = directory ?? await store.client.read('/control/v1/extensions', extensionList, controller.signal);
      controller.signal.throwIfAborted();
      if (revision === directoryRevision) observeInstalled(list);
      let next: ExtensionCatalog | null = null;
      if (hasReleaseTrust)
        next = refresh
          ? await store.client.write(
              '/control/v1/extensions/catalog/' + channel.value + '/refresh',
              null,
              extensionCatalog
            )
          : await store.client.read(
              '/control/v1/extensions/catalog/' + channel.value,
              extensionCatalog,
              controller.signal
            );
      controller.signal.throwIfAborted();
      if (!current()) return;
      if (!hasReleaseTrust) next = null;
      if (next) {
        await Promise.allSettled(staleLocalDetails().map(item => readLocal(item, controller.signal)));
        controller.signal.throwIfAborted();
        if (!current()) return;
      }
      if (catalog.value?.identity.sha256 !== next?.identity.sha256) catalogDetails.clear();
      catalog.value = next;
      if (!selected.value) selectedId.value = filtered.value[0] ? pluginRowId(filtered.value[0]) : '';
      if (selectedId.value) await select(selectedId.value);
    } catch (reason) {
      if (!controller.signal.aborted && current()) {
        error.value = reason instanceof Error ? reason.message : '插件读取失败';
      }
    } finally {
      if (owner === controller) busy.value = false;
    }
  }

  function observeInstalled(list: ExtensionDirectory): void {
    directoryRevision++;
    hasReleaseTrust = list.hasReleaseTrust;
    installed.value = list.items;
    const live = new Set(list.items.filter((item) => item.isInstalled).map((item) => item.extensionId));
    for (const id of localDetails.keys()) if (!live.has(id)) localDetails.delete(id);
  }

  function staleLocalDetails(): ExtensionState[] {
    return installed.value.filter(item => {
      const detail = localDetails.get(item.extensionId);
      return item.isInstalled && !!detail && detail.installedRevision !== item.installedRevision;
    });
  }

  async function adoptDirectory(list: ExtensionDirectory): Promise<void> {
    if (!visible() || !current()) return;
    const acquiredTrust = !hasReleaseTrust && list.hasReleaseTrust;
    observeInstalled(list);
    if (!list.hasReleaseTrust) { catalog.value = null; catalogDetails.clear(); }
    if (list.hasReleaseTrust && !busy.value && (acquiredTrust || staleLocalDetails().length)) {
      await load(false, list);
      return;
    }
    if (!selected.value) selectedId.value = filtered.value[0] ? pluginRowId(filtered.value[0]) : '';
    if (selectedId.value) await select(selectedId.value);
  }
  watch(view, (next, previous) => {
    Object.assign(states[previous], { search: search.value, kind: kind.value, order: order.value, descending: descending.value });
    const saved = states[next];
    search.value = saved.search; kind.value = saved.kind; order.value = saved.order; descending.value = saved.descending;
  });
  watch([view, kind, order, descending, search], () => {
    if (!filtered.value.some(item => pluginRowId(item) === selectedId.value))
      selectedId.value = filtered.value[0] ? pluginRowId(filtered.value[0]) : '';
    if (selectedId.value) void select(selectedId.value);
  });
  watch(local, (next, previous) => {
    if (view.value !== 'installed' || !visible()) return;
    if (selected.value) return;
    const prior = previous.find(item => 'local/' + item.candidateId === selectedId.value);
    const replacement = prior && next.find(item => item.extensionId === prior.extensionId && item.relativePath === prior.relativePath);
    if (replacement) void select('local/' + replacement.candidateId);
    else if (prior) selectedId.value = prior.extensionId;
    else if (filtered.value[0]) void select(pluginRowId(filtered.value[0]));
  });
  watch(channel, () => {
    catalog.value = null;
    catalogDetails.clear();
    if (visible()) void load(false);
  });
  watch(
    [visible, revision, () => store.state.preparationRevision],
    ([active]) => {
      if (active) void load(false);
      else {
        owner?.abort();
        detailOwner?.abort();
      }
    },
    { immediate: true }
  );
  onBeforeUnmount(() => {
    owner?.abort();
    detailOwner?.abort();
  });
  return {
    installed,
    catalog,
    view,
    selectedId,
    selected,
    rows,
    filtered,
    search,
    kind,
    order,
    descending,
    busy,
    detailLoading,
    error,
    detailError,
    details,
    channel,
    select,
    adoptDirectory,
    load
  };
}

export function compatiblePlugin(row: PluginRow, hostVersion: string): boolean {
  const minimum = row.candidate?.minHostVersion;
  if (!minimum) return true;
  const current = hostVersion.split('.').map(Number);
  const required = minimum.split('.').map(Number);
  for (let index = 0; index < 3; index++) {
    if (!Number.isFinite(current[index]) || !Number.isFinite(required[index])) return false;
    if (current[index] !== required[index]) return current[index]! > required[index]!;
  }
  return true;
}

interface PluginIndex { raw: string[]; romanized: { full: string; initials: string }[] }
interface PluginListRow {
  extensionId: string; name: string; summary: string; kind: string; artifactName?: string; metadata?: ExtensionMetadata;
}
const normalize = (value: string) => value.normalize('NFKC').toLocaleLowerCase('zh-CN');
const roman = (value: string) => normalize(value).normalize('NFD').replace(/\p{M}/gu, '').replace(/ü/g, 'v').replace(/[\s\-_.·'’]+/g, '');
const han = /\p{Script=Han}/u;
const nameOrder = new Intl.Collator('zh-CN-u-co-pinyin', { numeric: true, sensitivity: 'base' });
export function pluginIndex(row: PluginListRow): PluginIndex {
  const metadata = row.metadata;
  const names = metadata ? [metadata.displayName, metadata.gameName,
    ...Object.values(metadata.locales).flatMap(value => [value.displayName, value.gameName])] : [row.name];
  names.push(row.extensionId, row.artifactName || '');
  const raw = [...names, metadata?.summary || row.summary, metadata?.author || '', ...(metadata?.tags || []),
    ...Object.values(metadata?.locales || {}).map(value => value.summary)].map(normalize);
  return { raw, romanized: names.filter(name => han.test(name)).map(name => {
    const syllables = pinyin(name, { type: 'array', toneType: 'none', nonZh: 'consecutive' });
    return { full: roman(syllables.join('')), initials: roman(syllables.map(value => value[0] || '').join('')) };
  }) };
}
export function matchesPlugin(index: PluginIndex, query: string): boolean {
  const value = normalize(query.trim());
  if (!value || index.raw.some(field => field.includes(value))) return true;
  if (han.test(value)) return false;
  const compact = roman(value);
  return !!compact && index.romanized.some(name => name.full.includes(compact) || name.initials.includes(compact));
}
export function comparePlugins(left: PluginListRow, right: PluginListRow, field: string, descending: boolean): number {
  const direction = descending ? -1 : 1;
  if (field === 'created' || field === 'updated') {
    const first = left.metadata?.[field === 'created' ? 'createdAt' : 'updatedAt'];
    const second = right.metadata?.[field === 'created' ? 'createdAt' : 'updatedAt'];
    if (!first && second) return 1;
    if (first && !second) return -1;
    if (first && second) {
      const order = Date.parse(first) - Date.parse(second);
      if (order) return order * direction;
    }
  }
  const result = nameOrder.compare(left.name, right.name);
  return (field === 'name' ? result * direction : result) || left.extensionId.localeCompare(right.extensionId, 'en');
}
