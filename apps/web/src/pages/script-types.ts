import { computed, onBeforeUnmount, ref, shallowRef, watch } from 'vue';
import type { AutomationStore } from '../app/store';
import { locale } from '../app/locale';
import { extensionList, type ExtensionState } from '../control/extensions';
import { metadataText } from '../control/extension-metadata';
import { prepareExtensionIcons } from '../control/extension-icons';

export type ScriptChoice = { extensionId: string; label: string; artifact: string; driver?: boolean };

export function useScriptTypes(store: AutomationStore, active: () => boolean, requested?: () => boolean) {
  const installed = shallowRef<readonly ExtensionState[]>();
  function isDriver(item: ExtensionState): boolean {
    return item.kind === 'managed-code' && item.capabilities.includes('source.compile') && item.capabilities.includes('execution.drive');
  }
  const installedTypes = computed(() => installed.value?.filter(item => item.isInstalled &&
    (item.kind === 'data-specialized' || isDriver(item))));
  function selectableType(item: ExtensionState): boolean {
    return item.isInstalled && item.desiredEnabled && !!item.activationId && !item.unavailableReason &&
      item.capabilities.includes('task.adapt') && (item.kind === 'data-specialized' || isDriver(item));
  }
  const choices = computed<ScriptChoice[]>(() => (installedTypes.value ?? []).filter(selectableType)
    .map(item => ({ extensionId: item.extensionId, label: item.metadata ? metadataText(item.metadata, locale.value).displayName : item.artifactName || item.extensionId,
      driver: isDriver(item), artifact: item.artifactName || item.extensionId })).sort((a, b) => Number(!!b.driver) - Number(!!a.driver) || a.artifact.localeCompare(b.artifact, 'en')));
  const hasDriverChoice = computed(() => choices.value.some(choice => choice.driver));
  const loading = ref(false);
  const error = ref('');
  let owner: AbortController | undefined;
  const instance = () => store.state.capabilities?.instanceId;
  const readAllowed = () => store.can('extensions.read');
  const genericOnly = computed(() => !readAllowed() || !!installedTypes.value && !choices.value.length);
  async function refresh(): Promise<void> {
    if (!active() || !readAllowed()) return;
    owner?.abort();
    const current = new AbortController();
    const instanceId = instance();
    owner = current;
    loading.value = true;
    error.value = '';
    try {
      const catalog = await store.readEditorDirectory('extensions', extensionList, current.signal);
      current.signal.throwIfAborted();
      if (instance() !== instanceId) return;
      installed.value = catalog.items;
      const iconIds = catalog.items.filter(selectableType).map(item => item.extensionId);
      if (iconIds.length)
        await prepareExtensionIcons(store.client, catalog.items.filter(item => item.isInstalled), current.signal, iconIds)
          .catch(reason => { if (!current.signal.aborted) console.warn('Script type icons could not all be prepared', reason); });
    } catch {
      if (!current.signal.aborted) error.value = '未能读取可用脚本类型列表，请刷新页面或检查宿主服务状态后重试。';
    } finally {
      if (owner === current) loading.value = false;
    }
  }
  watch([instance, () => store.state.events?.extensionGeneration, readAllowed], () => {
    owner?.abort();
    installed.value = undefined;
    loading.value = false;
    void refresh();
  }, { immediate: true });
  watch(active, visible => {
    if (visible && !installed.value && !loading.value) void refresh();
  });
  if (requested) watch(requested, open => {
    if (open && !installed.value && !loading.value) void refresh();
  });
  onBeforeUnmount(() => owner?.abort());
  return { installed, choices, genericOnly, loading, error };
}
