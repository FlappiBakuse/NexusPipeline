import { watch } from 'vue';
import { abortable } from '../control/abortable';
import { clearExtensionIcons, prepareExtensionIcons } from '../control/extension-icons';
import { extensionList } from '../control/extensions';
import { retryRead } from '../control/read-retry';
import { clearGenericScriptIcons, prepareGenericScriptIcons } from '../control/script-icons';
import type { AutomationBundle } from '../control/wire.generated';
import type { AppRoute } from './navigation';
import type { AppStore } from './store';

function requestedIcons(bundle: AutomationBundle, page: AppRoute) {
  const extensions = new Map(bundle.scripts.map(script => [script.id, script.extensionId]));
  const ids = (scripts: Iterable<string>): string[] =>
    Array.from(new Set(Array.from(scripts, id => extensions.get(id)).filter((id): id is string => !!id)));
  const bound = ids(bundle.bindings.map(binding => binding.scriptId));
  const visible = page === 'users' || page === 'scripts' ? ids(extensions.keys()) :
    page === 'queues' ? ids(bundle.queues.flatMap(queue => queue.scriptIds.slice(0, 1))) : [];
  return { bound, visible };
}

export function startScriptIconPreparation(store: AppStore) {
  const owner = new AbortController();
  let ready!: () => void;
  const firstRun = new Promise<void>(resolve => { ready = resolve; });
  let hasDirectory = false;
  const stop = watch([
    () => store.state.capabilities,
    () => store.state.automation,
    () => store.state.page,
    () => store.state.events?.extensionGeneration,
    () => store.state.events?.initialExtensions,
    () => store.state.feedError
  ], async ([access, snapshot, page, , , feedError], previous, onCleanup) => {
    if (access?.capabilities.includes('automation.read') && snapshot && !feedError) {
      const { bundle } = snapshot;
      const visible = page === 'scripts' || page === 'users' ? bundle.scripts.map(script => script.id) :
        page === 'queues' ? bundle.queues.flatMap(queue => queue.scriptIds.slice(0, 1)) : [];
      prepareGenericScriptIcons(store.client, access.instanceId, snapshot, visible);
    } else clearGenericScriptIcons();
    if (!access?.capabilities.includes('extensions.read') || (previous.length && access.instanceId !== previous[0]?.instanceId)) {
      clearExtensionIcons();
      hasDirectory = false;
    }
    if (!access?.capabilities.includes('extensions.read') || !snapshot || feedError) {
      ready();
      return;
    }
    const { bound, visible } = requestedIcons(snapshot.bundle, page);
    if (!hasDirectory && !bound.length && !visible.length) {
      ready();
      return;
    }
    const refresh = new AbortController();
    onCleanup(() => refresh.abort());
    const session = AbortSignal.any([owner.signal, store.client.authoritySignal]);
    const signal = AbortSignal.any([session, refresh.signal]);
    try {
      const directory = await retryRead(() => store.readEditorDirectory('extensions', extensionList, signal), signal);
      signal.throwIfAborted();
      hasDirectory = true;
      const installed = directory.items.filter(item => item.isInstalled);
      // Requests already started remain owned by this session across route changes.
      const first = prepareExtensionIcons(store.client, installed, session, bound);
      if (visible.length) void prepareExtensionIcons(store.client, installed, session, visible).catch(() => {});
      await abortable(first, signal);
    } catch {
      // Invalid or unavailable icons leave the row's usual fallback visible.
    } finally {
      if (!signal.aborted) ready();
    }
  }, { immediate: true });
  return { ready: firstRun, dispose() { stop(); owner.abort(); clearGenericScriptIcons(); ready(); } };
}
