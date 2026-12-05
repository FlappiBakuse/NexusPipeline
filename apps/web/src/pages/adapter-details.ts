import type { ConfigurationStore } from '../app/store';
import { ControlFailure } from '../control/client';
import { extensionDetails, type ExtensionDetails, type ExtensionState, extensionList } from '../control/extensions';
import { computed, onBeforeUnmount, ref, watch } from 'vue';

type DetailStore = Pick<ConfigurationStore, 'state' | 'client' | 'can'>;
const remembered = new WeakMap<DetailStore['client'], {
  authority: AbortSignal;
  scope: string;
  details: ExtensionDetails;
}>();

export async function readAdapterDetails(store: DetailStore, extension: ExtensionState,
  signal: AbortSignal): Promise<ExtensionDetails> {
  const authority = store.client.authoritySignal;
  const scope = () => JSON.stringify([store.state.capabilities?.instanceId, store.state.capabilities?.hostVersion,
    store.state.events?.extensionGeneration, !!store.state.feedError, store.can('extensions.read'),
    extension.extensionId, extension.installedRevision, extension.activationId]);
  signal.throwIfAborted();
  if (!store.can('extensions.read')) throw new ControlFailure(403, 'control_capability_denied', undefined, undefined, false);
  const key = scope(), previous = remembered.get(store.client);
  const reusable = typeof store.state.events?.extensionGeneration === 'string' && !store.state.feedError;
  if (reusable && previous?.authority === authority && previous.scope === key) return previous.details;
  const details = await store.client.read('/control/v1/extensions/' + encodeURIComponent(extension.extensionId) + '/details',
    value => extensionDetails(value, extension.extensionId), AbortSignal.any([signal, authority]));
  signal.throwIfAborted();
  authority.throwIfAborted();
  if (scope() !== key || details.installedRevision !== extension.installedRevision)
    throw new TypeError('extension_details_revision_changed');
  if (reusable) remembered.set(store.client, { authority, scope: key, details });
  return details;
}

export function useAdapterAvailability(
  store: ConfigurationStore,
  extensionId: () => string | null,
  visible: () => boolean,
  unavailable: (reason?: unknown) => void
) {
  const extension = ref<ExtensionState | null>(null);
  const details = ref<ExtensionDetails>();
  const loadingExtension = ref(false);
  const available = computed(
    () =>
      extension.value?.isInstalled === true &&
      extension.value?.desiredEnabled === true &&
      !!extension.value?.activationId &&
      !extension.value?.unavailableReason &&
      Number(extension.value?.installedRevision) > 0
  );
  let owner: AbortController | undefined;
  watch(
    [visible, extensionId, () => store.state.capabilities?.instanceId, () => store.state.events?.extensionGeneration,
      () => store.can('extensions.read')],
    async ([shown, id, instance, _generation, allowed]) => {
      owner?.abort();
      extension.value = null;
      details.value = undefined;
      if (!shown || !id || !instance || !allowed) {
        loadingExtension.value = false;
        if (shown && id && !allowed) unavailable();
        return;
      }
      const current = new AbortController();
      owner = current;
      loadingExtension.value = true;
      try {
        const result = await store.readEditorDirectory('extensions', extensionList, current.signal);
        current.signal.throwIfAborted();
        extension.value =
          result.items.find((item) => item.extensionId === id) || null;
        if (!available.value) unavailable();
        else details.value = await readAdapterDetails(store, extension.value!, current.signal);
      } catch (error) {
        if (!current.signal.aborted) unavailable(error);
      } finally {
        if (owner === current) loadingExtension.value = false;
      }
    },
    { immediate: true }
  );
  onBeforeUnmount(() => owner?.abort());
  return { extension, details, loadingExtension, available };
}
