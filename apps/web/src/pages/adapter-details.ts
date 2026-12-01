import type { ConfigurationStore } from '../app/store-ports';
import { ControlFailure } from '../control/client';
import { extensionDetails, type ExtensionDetails, type ExtensionState } from '../control/extensions';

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
  if (!store.can('extensions.read')) throw new ControlFailure(403, 'control_capability_denied');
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
